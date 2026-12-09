package agent

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"math"
	"net/url"
	"regexp"
	"strings"
	"time"
)

const (
	maximumDiagnosticBatchSamples = 256
	maximumDiagnosticBatchBytes   = 1024 * 1024
)

var (
	errDiagnosticUnsupported = errors.New("diagnóstico não suportado neste ambiente")
	errDiagnosticPermission  = errors.New("permissão insuficiente para diagnóstico")
	diagnosticMetricPattern  = regexp.MustCompile(`^[a-z][a-z0-9]*(?:\.[a-z0-9_]+){1,4}$`)
	diagnosticGUIDPattern    = regexp.MustCompile(`(?i)^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$`)
)

type diagnosticBackend interface {
	Capabilities() []string
	Inventory(context.Context, Plan) (*DiagnosticInventory, []string, error)
	Power(context.Context, Plan) (*PowerState, []string, error)
	Sample(context.Context, Plan) ([]DiagnosticSample, []SensorCapability, []string, error)
	Events(context.Context, Plan) ([]TechnicalEvent, []string, error)
}

type unsupportedDiagnosticBackend struct{}

func (unsupportedDiagnosticBackend) Capabilities() []string { return nil }
func (unsupportedDiagnosticBackend) Inventory(context.Context, Plan) (*DiagnosticInventory, []string, error) {
	return nil, nil, errDiagnosticUnsupported
}
func (unsupportedDiagnosticBackend) Power(context.Context, Plan) (*PowerState, []string, error) {
	return nil, nil, errDiagnosticUnsupported
}
func (unsupportedDiagnosticBackend) Sample(context.Context, Plan) ([]DiagnosticSample, []SensorCapability, []string, error) {
	return nil, nil, nil, errDiagnosticUnsupported
}
func (unsupportedDiagnosticBackend) Events(context.Context, Plan) ([]TechnicalEvent, []string, error) {
	return nil, nil, errDiagnosticUnsupported
}

func isDiagnosticKind(kind string) bool {
	switch kind {
	case DiagnosticInventoryJob, DiagnosticSampleJob, DiagnosticPowerJob, DiagnosticEventsJob:
		return true
	default:
		return false
	}
}

func diagnosticPlanSupported(backend diagnosticBackend, kind string) bool {
	if backend == nil {
		return false
	}
	for _, capability := range backend.Capabilities() {
		if capability == kind {
			return true
		}
	}
	return false
}

func validateDiagnosticPlan(p Plan) error {
	if !isDiagnosticKind(p.Kind) {
		return errors.New("plano de diagnóstico em tipo de job diferente")
	}
	d := p.Diagnostic
	if d == nil || d.SchemaVersion != 1 || !identifierPattern.MatchString(d.RunID) || d.SessionID != "" && !identifierPattern.MatchString(d.SessionID) {
		return errors.New("plano de diagnóstico sem versão, run ou sessão válidos")
	}
	if p.DiskFingerprint != "" || p.DiskPath != "" || p.DiskSizeBytes != 0 || p.LogicalSectorBytes != 0 && p.LogicalSectorBytes != 512 || p.ImageID != "" || p.Challenge != "" || p.StreamID != "" || p.Clone != nil || p.Deployment != nil || p.Format != nil {
		return errors.New("plano de diagnóstico contém campos de disco ou implantação")
	}
	if d.ActionID != "" || d.ProposalID != "" || d.Parameters != nil {
		return errors.New("job de leitura não aceita ação, proposta ou parâmetros de mudança")
	}
	switch d.Profile {
	case "general_health", "thermal_idle", "power_efficiency", "gpu_idle", "performance", "stability", "storage_health", "custom_readonly":
	default:
		return errors.New("perfil de diagnóstico não permitido")
	}
	if d.DurationSeconds < 1 || d.DurationSeconds > 1800 || d.IntervalMilliseconds < 250 || d.IntervalMilliseconds > 60000 || d.LookbackHours < 1 || d.LookbackHours > 168 {
		return errors.New("duração, intervalo ou lookback de diagnóstico fora dos limites")
	}
	if len(d.MetricIDs) > 64 || len(d.ApprovedChannels) > 8 {
		return errors.New("plano de diagnóstico excede métricas ou canais")
	}
	allowedMetrics := map[string]bool{
		"cpu.usage.total": true, "cpu.usage.per_core": true, "memory.used.bytes": true, "memory.total.bytes": true,
		"cpu.package.temperature": true, "cpu.package.power": true, "cpu.frequency.effective": true, "cpu.frequency.requested": true, "cpu.throttling": true,
		"gpu.usage": true, "gpu.temperature": true, "gpu.power": true, "gpu.vram.used.bytes": true,
		"fan.rpm": true, "disk.temperature": true, "disk.health": true, "firmware.version": true,
		"disk.io.bytes_per_second": true, "network.io.bytes_per_second": true, "events.whea": true, "events.kernel_power": true,
	}
	seenMetrics := make(map[string]bool, len(d.MetricIDs))
	for _, metric := range d.MetricIDs {
		if len(metric) > 100 || !diagnosticMetricPattern.MatchString(metric) || !allowedMetrics[metric] || seenMetrics[metric] {
			return errors.New("métrica de diagnóstico inválida, duplicada ou fora do catálogo")
		}
		seenMetrics[metric] = true
	}
	allowedChannels := map[string]bool{"system": true, "application": true, "microsoft-windows-kernel-power": true, "microsoft-windows-whea-logger": true, "microsoft-windows-thermal-core-manager": true}
	seenChannels := make(map[string]bool, len(d.ApprovedChannels))
	for _, channel := range d.ApprovedChannels {
		normalized := strings.ToLower(channel)
		if len(channel) > 80 || !allowedChannels[normalized] || seenChannels[normalized] {
			return errors.New("canal de eventos inválido, duplicado ou não aprovado")
		}
		seenChannels[normalized] = true
	}
	return nil
}

func newDiagnosticResult(p Plan) DiagnosticResult {
	return DiagnosticResult{SchemaVersion: 1, RunID: p.Diagnostic.RunID, Outcome: "COMPLETED", Warnings: []string{}, Limitations: []string{}}
}

func marshalDiagnosticResult(result DiagnosticResult) string {
	data, _ := json.Marshal(result)
	return string(data)
}

func diagnosticFailure(result DiagnosticResult, err error) (string, error) {
	result.Warnings = append(result.Warnings, redactTechnicalText(err.Error(), 300))
	switch {
	case errors.Is(err, errDiagnosticUnsupported):
		result.Outcome = "UNSUPPORTED"
	case errors.Is(err, errDiagnosticPermission):
		result.Outcome = "PERMISSION_DENIED"
	default:
		result.Outcome = "FAILED"
		return marshalDiagnosticResult(result), err
	}
	return marshalDiagnosticResult(result), nil
}

func executeDiagnosticWithClient(ctx context.Context, p Plan, backend diagnosticBackend, client *Client, report func(context.Context, Plan, string, int64, int64) error) (string, error) {
	if err := validateDiagnosticPlan(p); err != nil {
		return "", err
	}
	result := newDiagnosticResult(p)
	if !diagnosticPlanSupported(backend, p.Kind) {
		result.Outcome = "UNSUPPORTED"
		result.Limitations = append(result.Limitations, "Capacidade não implementada ou não disponível neste ambiente.")
		return marshalDiagnosticResult(result), nil
	}
	var err error
	switch p.Kind {
	case DiagnosticInventoryJob:
		var inventory *DiagnosticInventory
		inventory, result.Warnings, err = backend.Inventory(ctx, p)
		result.Inventory = inventory
		if inventory != nil {
			result.Limitations = append(result.Limitations, inventory.Limitations...)
		}
	case DiagnosticPowerJob:
		result.Power, result.Warnings, err = backend.Power(ctx, p)
	case DiagnosticEventsJob:
		result.Events, result.Warnings, err = backend.Events(ctx, p)
	case DiagnosticSampleJob:
		return runDiagnosticSamplingWithClient(ctx, p, backend, client, report)
	}
	if err != nil {
		return diagnosticFailure(result, err)
	}
	result.Warnings = uniqueDiagnosticStrings(result.Warnings)
	result.Limitations = uniqueDiagnosticStrings(result.Limitations)
	if len(result.Limitations) > 0 || len(result.Warnings) > 0 {
		result.Outcome = "PARTIAL"
	}
	return marshalDiagnosticResult(result), nil
}

func uniqueDiagnosticStrings(values []string) []string {
	result := make([]string, 0, len(values))
	seen := make(map[string]bool, len(values))
	for _, value := range values {
		value = strings.TrimSpace(value)
		if value != "" && !seen[value] {
			seen[value] = true
			result = append(result, value)
		}
	}
	return result
}

type diagnosticBatchSender struct {
	ctx     context.Context
	client  *Client
	plan    Plan
	pending []DiagnosticSample
}

func makeDiagnosticBatch(p Plan, samples []DiagnosticSample) (DiagnosticBatch, error) {
	batch := DiagnosticBatch{SchemaVersion: 1, JobID: p.ID, RunID: p.Diagnostic.RunID, DeviceID: p.DeviceID, Samples: samples}
	encodedSamples, err := json.Marshal(samples)
	if err != nil {
		return batch, err
	}
	sum := sha256.Sum256(append([]byte(fmt.Sprintf("%s\x00%s\x00%s\x00", p.ID, p.Diagnostic.RunID, p.DeviceID)), encodedSamples...))
	batch.BatchID = fmt.Sprintf("%s-%s-%s-%s-%s", hex.EncodeToString(sum[0:4]), hex.EncodeToString(sum[4:6]), hex.EncodeToString(sum[6:8]), hex.EncodeToString(sum[8:10]), hex.EncodeToString(sum[10:16]))
	return batch, nil
}

func encodedDiagnosticBatch(p Plan, samples []DiagnosticSample) (DiagnosticBatch, []byte, error) {
	batch, err := makeDiagnosticBatch(p, samples)
	if err != nil {
		return batch, nil, err
	}
	data, err := json.Marshal(batch)
	if err != nil {
		return batch, nil, err
	}
	return batch, data, nil
}

func (s *diagnosticBatchSender) add(sample DiagnosticSample) error {
	candidate := append(append([]DiagnosticSample(nil), s.pending...), sample)
	_, data, err := encodedDiagnosticBatch(s.plan, candidate)
	if err != nil {
		return err
	}
	if len(s.pending) > 0 && (len(candidate) > maximumDiagnosticBatchSamples || len(data) > maximumDiagnosticBatchBytes) {
		if err := s.flush(); err != nil {
			return err
		}
		_, data, err = encodedDiagnosticBatch(s.plan, []DiagnosticSample{sample})
		if err != nil {
			return err
		}
	}
	if len(data) > maximumDiagnosticBatchBytes {
		return errors.New("amostra individual excede limite de 1 MiB")
	}
	s.pending = append(s.pending, sample)
	return nil
}

func (s *diagnosticBatchSender) flush() error {
	if len(s.pending) == 0 {
		return nil
	}
	batch, data, err := encodedDiagnosticBatch(s.plan, s.pending)
	if err != nil {
		return err
	}
	if err = s.client.sendDiagnosticBatchData(s.ctx, batch, data); err != nil {
		return err
	}
	s.pending = nil
	return nil
}

func (c *Client) SendDiagnosticBatch(ctx context.Context, batch DiagnosticBatch) error {
	data, err := json.Marshal(batch)
	if err != nil {
		return err
	}
	return c.sendDiagnosticBatchData(ctx, batch, data)
}

func (c *Client) sendDiagnosticBatchData(ctx context.Context, batch DiagnosticBatch, data []byte) error {
	if err := validateDiagnosticBatch(batch, time.Now()); err != nil {
		return err
	}
	if len(data) > maximumDiagnosticBatchBytes {
		return errors.New("lote de diagnóstico excede 1 MiB")
	}
	canonical, err := json.Marshal(batch)
	if err != nil || !bytes.Equal(canonical, data) {
		return errors.New("lote de diagnóstico não corresponde ao conteúdo validado")
	}
	var receipt DiagnosticBatchReceipt
	err = retryTransient(ctx, c, func() (int, error) {
		dataOut, status, err := c.Request(ctx, "POST", "/agent/v1/jobs/"+url.PathEscape(batch.JobID)+"/diagnostics/samples", bytes.NewReader(data), map[string]string{"Content-Type": "application/json"})
		if err == nil && len(dataOut) > 0 {
			err = json.Unmarshal(dataOut, &receipt)
		}
		return status, err
	})
	if err != nil {
		return err
	}
	if receipt.BatchID != batch.BatchID || receipt.Total < len(batch.Samples) || receipt.Accepted < 0 || receipt.Accepted > len(batch.Samples) || receipt.Accepted > receipt.Total || !receipt.Duplicate && receipt.Accepted != len(batch.Samples) || receipt.Duplicate && receipt.Accepted != 0 {
		return errors.New("recibo do lote de diagnóstico não confere")
	}
	return nil
}

func validateDiagnosticBatch(batch DiagnosticBatch, now time.Time) error {
	if batch.SchemaVersion != 1 || !identifierPattern.MatchString(batch.JobID) || !identifierPattern.MatchString(batch.RunID) || !identifierPattern.MatchString(batch.DeviceID) || !diagnosticGUIDPattern.MatchString(batch.BatchID) || len(batch.Samples) == 0 || len(batch.Samples) > maximumDiagnosticBatchSamples {
		return errors.New("lote de diagnóstico com identidade ou quantidade inválida")
	}
	sequences := make(map[int64]bool, len(batch.Samples))
	var previousElapsed int64 = -1
	for _, sample := range batch.Samples {
		if err := validateDiagnosticSample(sample, batch, now); err != nil {
			return err
		}
		if sequences[sample.Sequence] {
			return errors.New("sequência de amostra duplicada no lote")
		}
		if sample.ElapsedMs < previousElapsed {
			return errors.New("tempo de amostra não monotônico no lote")
		}
		previousElapsed = sample.ElapsedMs
		sequences[sample.Sequence] = true
	}
	return nil
}

func validateDiagnosticSample(sample DiagnosticSample, batch DiagnosticBatch, now time.Time) error {
	if sample.SchemaVersion != 1 || sample.RunID != batch.RunID || sample.DeviceID != batch.DeviceID || sample.Sequence < 0 || sample.ElapsedMs < 0 || sample.CapturedAtUTC.IsZero() || sample.CapturedAtUTC.After(now.Add(5*time.Minute)) || sample.CapturedAtUTC.Before(now.Add(-24*time.Hour)) {
		return errors.New("amostra com identidade, sequência ou timestamp inválido")
	}
	if len(sample.MetricID) == 0 || len(sample.MetricID) > 100 || len(sample.Source) == 0 || len(sample.Source) > 128 || len(sample.SensorID) == 0 || len(sample.SensorID) > 256 || len(sample.Unit) > 24 || len(sample.Flags) > 16 {
		return errors.New("amostra com metadados inválidos")
	}
	if sample.Value != nil && (math.IsNaN(*sample.Value) || math.IsInf(*sample.Value, 0)) {
		return errors.New("amostra contém NaN ou Infinity")
	}
	switch sample.Quality {
	case "MEASURED", "ESTIMATED":
		if sample.Value == nil {
			return errors.New("amostra medida sem valor")
		}
	case "UNSUPPORTED", "PERMISSION_DENIED", "ERROR", "STALE":
		if sample.Value != nil {
			return errors.New("amostra ausente deve ter valor nulo")
		}
	default:
		return errors.New("qualidade de amostra desconhecida")
	}
	return nil
}

func runDiagnosticSamplingWithClient(ctx context.Context, p Plan, backend diagnosticBackend, client *Client, report func(context.Context, Plan, string, int64, int64) error) (string, error) {
	result := newDiagnosticResult(p)
	start := time.Now()
	duration := time.Duration(p.Diagnostic.DurationSeconds) * time.Second
	interval := time.Duration(p.Diagnostic.IntervalMilliseconds) * time.Millisecond
	sender := &diagnosticBatchSender{ctx: ctx, client: client, plan: p}
	capabilities := make(map[string]SensorCapability)
	unavailable := make(map[string]string)
	measured := 0
	stale := 0
	flushSamples := func(samples []DiagnosticSample, sequence *int64) error {
		for i := range samples {
			sample := samples[i]
			sample.SchemaVersion = 1
			sample.RunID = p.Diagnostic.RunID
			sample.DeviceID = p.DeviceID
			sample.Sequence = *sequence
			(*sequence)++
			sample.ElapsedMs = time.Since(start).Milliseconds()
			if sample.CapturedAtUTC.IsZero() {
				sample.CapturedAtUTC = time.Now().UTC()
			}
			if sample.Flags == nil {
				sample.Flags = []string{}
			}
			switch sample.Quality {
			case "MEASURED", "ESTIMATED":
				measured++
				delete(unavailable, sample.MetricID)
			case "STALE":
				stale++
			default:
				unavailable[sample.MetricID] = sample.Quality
			}
			if err := sender.add(sample); err != nil {
				return err
			}
		}
		return nil
	}
	var sequence int64
	for {
		if err := ctx.Err(); err != nil {
			return diagnosticFailure(result, err)
		}
		samples, caps, warnings, err := backend.Sample(ctx, p)
		result.Warnings = append(result.Warnings, warnings...)
		for _, capability := range caps {
			capabilities[capability.Source+"\x00"+capability.SensorID+"\x00"+capability.MetricID] = capability
		}
		if err != nil {
			return diagnosticFailure(result, err)
		}
		if err = flushSamples(samples, &sequence); err != nil {
			return diagnosticFailure(result, err)
		}
		elapsed := time.Since(start)
		if elapsed >= duration {
			break
		}
		if report != nil {
			if err = report(ctx, p, "SAMPLING", elapsed.Milliseconds(), duration.Milliseconds()); err != nil {
				return diagnosticFailure(result, err)
			}
		}
		wait := interval
		if remaining := duration - elapsed; wait > remaining {
			wait = remaining
		}
		timer := time.NewTimer(wait)
		select {
		case <-ctx.Done():
			timer.Stop()
			return diagnosticFailure(result, ctx.Err())
		case <-timer.C:
		}
	}
	if err := sender.flush(); err != nil {
		return diagnosticFailure(result, err)
	}
	for _, capability := range capabilities {
		result.SensorCapabilities = append(result.SensorCapabilities, capability)
	}
	for metric, quality := range unavailable {
		result.Limitations = append(result.Limitations, "Métrica "+metric+" sem medição: "+quality+".")
	}
	result.Warnings = uniqueDiagnosticStrings(result.Warnings)
	result.Limitations = uniqueDiagnosticStrings(result.Limitations)
	switch {
	case measured == 0 && stale == 0 && len(unavailable) > 0:
		allDenied := true
		for _, quality := range unavailable {
			allDenied = allDenied && quality == "PERMISSION_DENIED"
		}
		if allDenied {
			result.Outcome = "PERMISSION_DENIED"
		} else {
			result.Outcome = "UNSUPPORTED"
		}
	case len(unavailable) > 0 || measured == 0 || len(result.Warnings) > 0:
		result.Outcome = "PARTIAL"
	}
	return marshalDiagnosticResult(result), nil
}

func (r *Runner) executeDiagnostic(ctx context.Context, p Plan) (string, error) {
	backend := r.diagnostics
	if backend == nil {
		backend = newRescueDiagnosticBackend(r.Options.FixtureDir)
		r.diagnostics = backend
	}
	return executeDiagnosticWithClient(ctx, p, backend, r.Client, r.report)
}

var (
	technicalPathPattern   = regexp.MustCompile(`(?i)(?:[A-Z]:\\[^\s"']+|/(?:home|root|users)/[^\s"']+)`)
	technicalIPv4Pattern   = regexp.MustCompile(`\b(?:\d{1,3}\.){3}\d{1,3}\b`)
	technicalSecretPattern = regexp.MustCompile(`(?i)\b(token|password|secret|serial(?:number)?|user(?:name)?)=([^\s,;]+)`)
)

func redactTechnicalText(text string, maximum int) string {
	text = strings.Map(func(r rune) rune {
		if r == '\n' || r == '\r' || r == '\t' || r >= 32 && r != 127 {
			return r
		}
		return -1
	}, strings.TrimSpace(text))
	text = technicalPathPattern.ReplaceAllString(text, "<caminho-redigido>")
	text = technicalIPv4Pattern.ReplaceAllString(text, "<ip-redigido>")
	text = technicalSecretPattern.ReplaceAllString(text, "${1}=<redigido>")
	if len(text) > maximum {
		text = text[:maximum]
	}
	return text
}
