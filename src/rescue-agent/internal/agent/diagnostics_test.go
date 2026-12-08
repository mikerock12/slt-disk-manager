package agent

import (
	"bytes"
	"context"
	"crypto"
	"crypto/rand"
	"crypto/rsa"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"io"
	"math"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

const (
	diagnosticTestJobID     = "11111111-1111-4111-8111-111111111111"
	diagnosticTestDeviceID  = "22222222-2222-4222-8222-222222222222"
	diagnosticTestRunID     = "33333333-3333-4333-8333-333333333333"
	diagnosticTestSessionID = "44444444-4444-4444-8444-444444444444"
)

func diagnosticTestPlan(kind string) Plan {
	return Plan{
		ID: diagnosticTestJobID, Kind: kind, DeviceID: diagnosticTestDeviceID, LogicalSectorBytes: 512,
		Consent: true, ExpiresAtUTC: time.Now().Add(time.Hour),
		Diagnostic: &DiagnosticPlan{
			SchemaVersion: 1, RunID: diagnosticTestRunID, SessionID: diagnosticTestSessionID, Profile: "custom_readonly",
			DurationSeconds: 1, IntervalMilliseconds: 250, MetricIDs: []string{"memory.total.bytes"}, ApprovedChannels: []string{"System"}, LookbackHours: 1,
		},
	}
}

func diagnosticFloat(value float64) *float64 { return &value }

func diagnosticTestSample(sequence int64) DiagnosticSample {
	return DiagnosticSample{
		SchemaVersion: 1, RunID: diagnosticTestRunID, DeviceID: diagnosticTestDeviceID, Sequence: sequence,
		CapturedAtUTC: time.Now().UTC(), ElapsedMs: sequence, MetricID: "memory.total.bytes", Value: diagnosticFloat(1024),
		Unit: "bytes", Source: "fixture", SensorID: "fixture:memory", Quality: "MEASURED", PowerSource: "AC", Flags: []string{},
	}
}

func TestDiagnosticPlanValidationMatchesController(t *testing.T) {
	for _, kind := range []string{DiagnosticInventoryJob, DiagnosticSampleJob, DiagnosticPowerJob, DiagnosticEventsJob} {
		p := diagnosticTestPlan(kind)
		if err := validateDiagnosticPlan(p); err != nil {
			t.Fatalf("%s: %v", kind, err)
		}
	}
	p := diagnosticTestPlan(DiagnosticInventoryJob)
	p.Diagnostic.SessionID = ""
	p.LogicalSectorBytes = 0
	if err := validateDiagnosticPlan(p); err != nil {
		t.Fatalf("panel-native diagnostic rejected: %v", err)
	}
	key, cert, _ := testCertificate(t)
	payload, _ := json.Marshal(p)
	hash := sha256.Sum256(payload)
	signature, err := rsa.SignPKCS1v15(rand.Reader, key, crypto.SHA256, hash[:])
	if err != nil {
		t.Fatal(err)
	}
	if _, err = VerifyAssignment(SignedAssignment{Payload: payload, Signature: signature}, cert, p.DeviceID, time.Now()); err != nil {
		t.Fatalf("valid signed diagnostic rejected: %v", err)
	}
}

func TestDiagnosticPlanRejectsUnsafeOrUnknownFields(t *testing.T) {
	value := 1
	cases := []struct {
		name   string
		mutate func(*Plan)
	}{
		{"missing diagnostic", func(p *Plan) { p.Diagnostic = nil }},
		{"schema", func(p *Plan) { p.Diagnostic.SchemaVersion = 2 }},
		{"run", func(p *Plan) { p.Diagnostic.RunID = "../run" }},
		{"session", func(p *Plan) { p.Diagnostic.SessionID = "bad session" }},
		{"profile", func(p *Plan) { p.Diagnostic.Profile = "stress" }},
		{"duration", func(p *Plan) { p.Diagnostic.DurationSeconds = 1801 }},
		{"interval", func(p *Plan) { p.Diagnostic.IntervalMilliseconds = 249 }},
		{"lookback", func(p *Plan) { p.Diagnostic.LookbackHours = 169 }},
		{"disk path", func(p *Plan) { p.DiskPath = "/dev/sda" }},
		{"disk size", func(p *Plan) { p.DiskSizeBytes = 512 }},
		{"unexpected sector", func(p *Plan) { p.LogicalSectorBytes = 4096 }},
		{"clone", func(p *Plan) { p.Clone = &CloneOptions{Strategy: "EXACT_RAW"} }},
		{"action", func(p *Plan) { p.Diagnostic.ActionID = "cpu_boost_disable" }},
		{"parameters", func(p *Plan) { p.Diagnostic.Parameters = &DiagnosticActionParameters{Value: &value} }},
		{"unknown metric", func(p *Plan) { p.Diagnostic.MetricIDs = []string{"shell.execute"} }},
		{"duplicate metric", func(p *Plan) { p.Diagnostic.MetricIDs = []string{"memory.total.bytes", "memory.total.bytes"} }},
		{"unknown channel", func(p *Plan) { p.Diagnostic.ApprovedChannels = []string{"Security"} }},
		{"duplicate channel", func(p *Plan) { p.Diagnostic.ApprovedChannels = []string{"System", "system"} }},
	}
	for _, test := range cases {
		t.Run(test.name, func(t *testing.T) {
			p := diagnosticTestPlan(DiagnosticSampleJob)
			test.mutate(&p)
			if err := validateDiagnosticPlan(p); err == nil {
				t.Fatal("invalid diagnostic plan accepted")
			}
		})
	}
	p := diagnosticTestPlan("INVENTORY")
	if err := validateDiagnosticPlan(p); err == nil {
		t.Fatal("diagnostic payload accepted in legacy inventory job")
	}
}

func TestDiagnosticBatchUsesDeterministicGUIDAndRetriesIdentically(t *testing.T) {
	p := diagnosticTestPlan(DiagnosticSampleJob)
	sample := diagnosticTestSample(0)
	batch, err := makeDiagnosticBatch(p, []DiagnosticSample{sample})
	if err != nil {
		t.Fatal(err)
	}
	if !diagnosticGUIDPattern.MatchString(batch.BatchID) {
		t.Fatalf("batchId is not a GUID: %q", batch.BatchID)
	}
	again, _ := makeDiagnosticBatch(p, []DiagnosticSample{sample})
	if again.BatchID != batch.BatchID {
		t.Fatal("identical content produced a different batchId")
	}
	changedSample := diagnosticTestSample(0)
	changedSample.Value = diagnosticFloat(2048)
	changed, _ := makeDiagnosticBatch(p, []DiagnosticSample{changedSample})
	if changed.BatchID == batch.BatchID {
		t.Fatal("changed content reused batchId")
	}
	saved := fetchRetryDelays
	fetchRetryDelays = []time.Duration{time.Millisecond, time.Millisecond}
	defer func() { fetchRetryDelays = saved }()
	var calls atomic.Int32
	var mu sync.Mutex
	var bodies [][]byte
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		call := calls.Add(1)
		body, _ := io.ReadAll(r.Body)
		mu.Lock()
		bodies = append(bodies, body)
		mu.Unlock()
		if call == 1 {
			http.Error(w, "temporary", http.StatusServiceUnavailable)
			return
		}
		var received DiagnosticBatch
		if err := json.Unmarshal(body, &received); err != nil {
			t.Error(err)
		}
		w.Header().Set("Content-Type", "application/json")
		if call == 2 {
			json.NewEncoder(w).Encode(DiagnosticBatchReceipt{BatchID: received.BatchID, Accepted: len(received.Samples), Total: 1400})
			return
		}
		json.NewEncoder(w).Encode(DiagnosticBatchReceipt{BatchID: received.BatchID, Accepted: 0, Total: 1400, Duplicate: true})
	}))
	defer server.Close()
	client := &Client{base: server.URL, HTTP: server.Client()}
	if err := client.SendDiagnosticBatch(context.Background(), batch); err != nil {
		t.Fatal(err)
	}
	if err := client.SendDiagnosticBatch(context.Background(), batch); err != nil {
		t.Fatal(err)
	}
	if calls.Load() != 3 || len(bodies) != 3 || !bytes.Equal(bodies[0], bodies[1]) || !bytes.Equal(bodies[1], bodies[2]) {
		t.Fatalf("retry was not byte-identical: calls=%d bodies=%d", calls.Load(), len(bodies))
	}
}

type fakeDiagnosticBackend struct {
	capabilities []string
	samples      func() ([]DiagnosticSample, []SensorCapability, []string, error)
	inventory    func() (*DiagnosticInventory, []string, error)
	power        func() (*PowerState, []string, error)
	events       func() ([]TechnicalEvent, []string, error)
}

func (f *fakeDiagnosticBackend) Capabilities() []string { return f.capabilities }
func (f *fakeDiagnosticBackend) Sample(context.Context, Plan) ([]DiagnosticSample, []SensorCapability, []string, error) {
	if f.samples == nil {
		return nil, nil, nil, errDiagnosticUnsupported
	}
	return f.samples()
}
func (f *fakeDiagnosticBackend) Inventory(context.Context, Plan) (*DiagnosticInventory, []string, error) {
	if f.inventory == nil {
		return nil, nil, errDiagnosticUnsupported
	}
	return f.inventory()
}
func (f *fakeDiagnosticBackend) Power(context.Context, Plan) (*PowerState, []string, error) {
	if f.power == nil {
		return nil, nil, errDiagnosticUnsupported
	}
	return f.power()
}
func (f *fakeDiagnosticBackend) Events(context.Context, Plan) ([]TechnicalEvent, []string, error) {
	if f.events == nil {
		return nil, nil, errDiagnosticUnsupported
	}
	return f.events()
}

func TestDiagnosticSamplingSplitsAt256AndKeepsMonotonicSequences(t *testing.T) {
	p := diagnosticTestPlan(DiagnosticSampleJob)
	backend := &fakeDiagnosticBackend{capabilities: []string{DiagnosticSampleJob}}
	var sampleCalls atomic.Int32
	backend.samples = func() ([]DiagnosticSample, []SensorCapability, []string, error) {
		if sampleCalls.Add(1) > 1 {
			return nil, nil, nil, nil
		}
		samples := make([]DiagnosticSample, 257)
		for i := range samples {
			samples[i] = diagnosticTestSample(0)
			samples[i].CapturedAtUTC = time.Time{}
		}
		return samples, []SensorCapability{{SensorID: "fixture", MetricID: "memory.total.bytes", Available: true}}, nil, nil
	}
	var mu sync.Mutex
	var batches []DiagnosticBatch
	total := 0
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		var batch DiagnosticBatch
		if err := json.NewDecoder(r.Body).Decode(&batch); err != nil {
			t.Error(err)
		}
		mu.Lock()
		batches = append(batches, batch)
		total += len(batch.Samples)
		receipt := DiagnosticBatchReceipt{BatchID: batch.BatchID, Accepted: len(batch.Samples), Total: total}
		mu.Unlock()
		json.NewEncoder(w).Encode(receipt)
	}))
	defer server.Close()
	client := &Client{base: server.URL, HTTP: server.Client()}
	details, err := executeDiagnosticWithClient(context.Background(), p, backend, client, nil)
	if err != nil {
		t.Fatal(err)
	}
	var result DiagnosticResult
	if err := json.Unmarshal([]byte(details), &result); err != nil {
		t.Fatal(err)
	}
	if result.Outcome != "COMPLETED" || len(batches) != 2 || len(batches[0].Samples) != 256 || len(batches[1].Samples) != 1 {
		t.Fatalf("unexpected split/outcome: %s batches=%d", result.Outcome, len(batches))
	}
	var previousSequence int64 = -1
	var previousElapsed int64 = -1
	for _, batch := range batches {
		data, _ := json.Marshal(batch)
		if len(data) > maximumDiagnosticBatchBytes || !diagnosticGUIDPattern.MatchString(batch.BatchID) {
			t.Fatal("batch exceeds contract")
		}
		for _, sample := range batch.Samples {
			if sample.Sequence <= previousSequence || sample.ElapsedMs < previousElapsed {
				t.Fatalf("non-monotonic sample: %+v", sample)
			}
			previousSequence, previousElapsed = sample.Sequence, sample.ElapsedMs
		}
	}
}

func TestDiagnosticBatchRejectsLimitsNaNAndCancelledContext(t *testing.T) {
	p := diagnosticTestPlan(DiagnosticSampleJob)
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		t.Error("rejected batch reached HTTP server")
	}))
	defer server.Close()
	client := &Client{base: server.URL, HTTP: server.Client()}
	samples := make([]DiagnosticSample, 257)
	for i := range samples {
		samples[i] = diagnosticTestSample(int64(i))
	}
	batch, _ := makeDiagnosticBatch(p, samples)
	if err := client.SendDiagnosticBatch(context.Background(), batch); err == nil {
		t.Fatal("257 samples accepted")
	}
	oversized := diagnosticTestSample(0)
	oversized.OriginalLabel = strings.Repeat("x", maximumDiagnosticBatchBytes)
	batch, _ = makeDiagnosticBatch(p, []DiagnosticSample{oversized})
	if err := client.SendDiagnosticBatch(context.Background(), batch); err == nil {
		t.Fatal("batch larger than 1 MiB accepted")
	}
	nan := diagnosticTestSample(0)
	nan.Value = diagnosticFloat(math.NaN())
	batch, _ = makeDiagnosticBatch(p, []DiagnosticSample{nan})
	if err := client.SendDiagnosticBatch(context.Background(), batch); err == nil {
		t.Fatal("NaN accepted")
	}
	valid, _ := makeDiagnosticBatch(p, []DiagnosticSample{diagnosticTestSample(0)})
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	if err := client.SendDiagnosticBatch(ctx, valid); !errors.Is(err, context.Canceled) {
		t.Fatalf("cancelled send not honored: %v", err)
	}
}

func TestDiagnosticCancellationReturnsFailedResultWithoutFlush(t *testing.T) {
	p := diagnosticTestPlan(DiagnosticSampleJob)
	p.Diagnostic.DurationSeconds = 30
	var calls atomic.Int32
	backend := &fakeDiagnosticBackend{capabilities: []string{DiagnosticSampleJob}}
	backend.samples = func() ([]DiagnosticSample, []SensorCapability, []string, error) {
		calls.Add(1)
		sample := diagnosticTestSample(0)
		sample.CapturedAtUTC = time.Time{}
		return []DiagnosticSample{sample}, nil, nil, nil
	}
	cancel := errors.New("cancelamento solicitado pelo Controller")
	details, err := executeDiagnosticWithClient(context.Background(), p, backend, nil, func(context.Context, Plan, string, int64, int64) error { return cancel })
	if !errors.Is(err, cancel) || calls.Load() != 1 {
		t.Fatalf("cancellation not cooperative: err=%v calls=%d", err, calls.Load())
	}
	var result DiagnosticResult
	if json.Unmarshal([]byte(details), &result) != nil || result.Outcome != "FAILED" {
		t.Fatalf("unexpected cancellation result: %s", details)
	}
}

func TestDiagnosticUnsupportedAndWinPECapabilities(t *testing.T) {
	p := diagnosticTestPlan(DiagnosticSampleJob)
	details, err := executeDiagnosticWithClient(context.Background(), p, unsupportedDiagnosticBackend{}, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	var result DiagnosticResult
	json.Unmarshal([]byte(details), &result)
	if result.Outcome != "UNSUPPORTED" {
		t.Fatalf("unsupported sampling reported success: %s", details)
	}
	platform := &peFakePlatform{disks: []Disk{{ID: "synthetic", Model: "FIXTURE ONLY", Path: `\\.\PhysicalDrive99`}}}
	backend := newWinPEDiagnosticBackend(platform, "GPT_UEFI", nil)
	backend.power = func() (string, error) { return "AC", nil }
	if len(backend.Capabilities()) != 2 || diagnosticPlanSupported(backend, DiagnosticSampleJob) || diagnosticPlanSupported(backend, DiagnosticEventsJob) {
		t.Fatal("WinPE advertised unimplemented sensors/events")
	}
	p = diagnosticTestPlan(DiagnosticInventoryJob)
	details, err = executeDiagnosticWithClient(context.Background(), p, backend, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	json.Unmarshal([]byte(details), &result)
	if result.Outcome != "PARTIAL" || result.Inventory == nil || len(result.Inventory.Disks) != 1 || result.Inventory.Disks[0].Model != "FIXTURE ONLY" {
		t.Fatalf("WinPE inventory was not honestly partial: %s", details)
	}
	p = diagnosticTestPlan(DiagnosticPowerJob)
	details, err = executeDiagnosticWithClient(context.Background(), p, backend, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	json.Unmarshal([]byte(details), &result)
	if result.Outcome != "PARTIAL" || result.Power == nil || result.Power.PowerSource != "AC" || result.Power.BoostSupported {
		t.Fatalf("WinPE power result invalid: %s", details)
	}
	p = diagnosticTestPlan(DiagnosticSampleJob)
	details, err = executeDiagnosticWithClient(context.Background(), p, backend, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	json.Unmarshal([]byte(details), &result)
	if result.Outcome != "UNSUPPORTED" {
		t.Fatalf("WinPE sampling did not report UNSUPPORTED: %s", details)
	}
}

func TestDiagnosticPermissionDeniedIsAContractResult(t *testing.T) {
	p := diagnosticTestPlan(DiagnosticEventsJob)
	backend := &fakeDiagnosticBackend{capabilities: []string{DiagnosticEventsJob}}
	backend.events = func() ([]TechnicalEvent, []string, error) {
		return nil, []string{"Canal Application não suportado."}, errDiagnosticPermission
	}
	details, err := executeDiagnosticWithClient(context.Background(), p, backend, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	var result DiagnosticResult
	if json.Unmarshal([]byte(details), &result) != nil || result.Outcome != "PERMISSION_DENIED" || len(result.Warnings) != 2 {
		t.Fatalf("permission outcome mismatch: %s", details)
	}
}

func TestDiagnosticBatchRejectsNonMonotonicElapsedTime(t *testing.T) {
	p := diagnosticTestPlan(DiagnosticSampleJob)
	first := diagnosticTestSample(0)
	first.ElapsedMs = 20
	second := diagnosticTestSample(1)
	second.ElapsedMs = 10
	batch, _ := makeDiagnosticBatch(p, []DiagnosticSample{first, second})
	client := &Client{}
	if err := client.SendDiagnosticBatch(context.Background(), batch); err == nil || !strings.Contains(err.Error(), "monotônico") {
		t.Fatalf("non-monotonic batch accepted: %v", err)
	}
}

func TestDiagnosticSampleJSONUsesNullForUnavailable(t *testing.T) {
	sample := diagnosticTestSample(0)
	sample.Value = nil
	sample.Quality = "UNSUPPORTED"
	data, err := json.Marshal(sample)
	if err != nil {
		t.Fatal(err)
	}
	if !bytes.Contains(data, []byte(`"value":null`)) || !bytes.Contains(data, []byte(`"capturedAtUtc"`)) || !bytes.Contains(data, []byte(`"metricId"`)) {
		t.Fatalf("diagnostic JSON contract mismatch: %s", data)
	}
}
