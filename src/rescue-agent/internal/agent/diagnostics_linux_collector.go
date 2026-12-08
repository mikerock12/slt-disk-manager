package agent

import (
	"bufio"
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"sort"
	"strconv"
	"strings"
	"time"
)

type diagnosticCommandRunner func(context.Context, string, ...string) ([]byte, error)

type linuxDiagnosticBackend struct {
	sysRoot     string
	procRoot    string
	etcRoot     string
	fixtureDir  string
	run         diagnosticCommandRunner
	journalctl  string
	smartctl    string
	now         func() time.Time
	cpuPrevious map[string]cpuDiagnosticTimes
	energy      map[string]energyDiagnosticReading
}

type cpuDiagnosticTimes struct {
	total uint64
	idle  uint64
}

type energyDiagnosticReading struct {
	value float64
	at    time.Time
}

func newLinuxDiagnosticBackend(fixtureDir string) *linuxDiagnosticBackend {
	backend := &linuxDiagnosticBackend{
		sysRoot: "/sys", procRoot: "/proc", etcRoot: "/etc", fixtureDir: fixtureDir,
		run: runDiagnosticCommand, now: time.Now, cpuPrevious: map[string]cpuDiagnosticTimes{}, energy: map[string]energyDiagnosticReading{},
	}
	if path, err := exec.LookPath("journalctl"); err == nil {
		backend.journalctl = path
	}
	if path, err := exec.LookPath("smartctl"); err == nil {
		backend.smartctl = path
	}
	return backend
}

func (l *linuxDiagnosticBackend) Capabilities() []string {
	capabilities := []string{DiagnosticInventoryJob, DiagnosticSampleJob}
	if l.powerSource() != "UNKNOWN" {
		capabilities = append(capabilities, DiagnosticPowerJob)
	}
	if l.journalctl != "" {
		capabilities = append(capabilities, DiagnosticEventsJob)
	}
	return capabilities
}

func (l *linuxDiagnosticBackend) Inventory(ctx context.Context, p Plan) (*DiagnosticInventory, []string, error) {
	hostname, _ := os.Hostname()
	inventory := &DiagnosticInventory{DeviceID: p.DeviceID, Hostname: hostname, OS: runtime.GOOS + " " + runtime.GOARCH, Mode: "RESCUE", Architecture: runtime.GOARCH, LogicalCPUs: runtime.NumCPU(), Limitations: []string{}}
	warnings := []string{}
	dmiFiles := map[string]string{"manufacturer": "sys_vendor", "model": "product_name", "biosVersion": "bios_version", "biosDate": "bios_date", "boardVendor": "board_vendor", "boardName": "board_name", "chassis": "chassis_type"}
	inventory.DMI = map[string]string{}
	for key, name := range dmiFiles {
		value, err := readDiagnosticText(filepath.Join(l.sysRoot, "class", "dmi", "id", name), 256)
		if err == nil {
			inventory.DMI[key] = value
			switch key {
			case "manufacturer":
				inventory.Manufacturer = value
			case "model":
				inventory.Model = value
			case "biosVersion":
				inventory.BIOSVersion = value
			}
		}
	}
	if len(inventory.DMI) == 0 {
		inventory.DMI = nil
		inventory.Limitations = append(inventory.Limitations, "DMI/BIOS não exposto ou sem permissão neste Rescue.")
	}
	if _, err := os.Stat(filepath.Join(l.sysRoot, "firmware", "efi")); err == nil {
		inventory.Firmware = "UEFI"
	} else {
		inventory.Firmware = "LEGACY_OR_UNKNOWN"
	}
	if data, err := os.ReadFile(filepath.Join(l.etcRoot, "os-release")); err == nil {
		for _, line := range strings.Split(string(data), "\n") {
			if value, ok := strings.CutPrefix(line, "PRETTY_NAME="); ok {
				inventory.OS = strings.Trim(strings.TrimSpace(value), `"`)
				break
			}
		}
	}
	if data, err := os.ReadFile(filepath.Join(l.procRoot, "cpuinfo")); err == nil {
		scanner := bufio.NewScanner(bytes.NewReader(data))
		for scanner.Scan() {
			key, value, ok := strings.Cut(scanner.Text(), ":")
			key = strings.TrimSpace(key)
			if ok && (key == "model name" || key == "Model" || key == "Hardware") {
				inventory.CPUModel = strings.TrimSpace(value)
				break
			}
		}
	}
	if inventory.CPUModel == "" {
		inventory.Limitations = append(inventory.Limitations, "Modelo de CPU não identificado pelo procfs.")
	}
	if total, ok := l.memoryTotal(); ok {
		inventory.MemoryTotalBytes = &total
	}
	if data, err := readDiagnosticText(filepath.Join(l.procRoot, "uptime"), 128); err == nil {
		if fields := strings.Fields(data); len(fields) > 0 {
			if seconds, err := strconv.ParseFloat(fields[0], 64); err == nil && seconds >= 0 {
				inventory.UptimeSeconds = &seconds
			}
		}
	}
	disks, err := CollectDisks(ctx, l.fixtureDir)
	if err != nil {
		warnings = append(warnings, "Inventário de discos indisponível: "+redactTechnicalText(err.Error(), 200))
		inventory.Limitations = append(inventory.Limitations, "Discos e SMART não foram enumerados.")
		return inventory, warnings, nil
	}
	inventory.Disks = disks
	if l.smartctl == "" {
		inventory.Limitations = append(inventory.Limitations, "smartctl não está instalado; saúde SMART detalhada indisponível.")
		return inventory, warnings, nil
	}
	for _, disk := range disks {
		data, err := l.smartJSON(ctx, disk.Path)
		if err != nil {
			warnings = append(warnings, "SMART indisponível para disco "+disk.ID+": "+redactTechnicalText(err.Error(), 160))
			continue
		}
		health, temperature := parseDiagnosticSmart(data)
		inventory.Storage = append(inventory.Storage, DiagnosticStorageHealth{DiskID: disk.ID, Model: disk.Model, Health: health, TemperatureC: temperature, Source: "smartctl"})
	}
	return inventory, warnings, nil
}

func (l *linuxDiagnosticBackend) Power(context.Context, Plan) (*PowerState, []string, error) {
	source := l.powerSource()
	if source == "UNKNOWN" {
		return nil, nil, errDiagnosticUnsupported
	}
	warnings := []string{"Plano, boost e limites de CPU do Windows instalado não são lidos nem alterados pelo Rescue Linux."}
	return &PowerState{PowerSource: source, BoostSupported: false, Warnings: append([]string(nil), warnings...)}, warnings, nil
}

func (l *linuxDiagnosticBackend) Sample(ctx context.Context, p Plan) ([]DiagnosticSample, []SensorCapability, []string, error) {
	requested := append([]string(nil), p.Diagnostic.MetricIDs...)
	if len(requested) == 0 {
		requested = []string{"cpu.usage.total", "memory.used.bytes", "memory.total.bytes", "cpu.package.temperature", "cpu.package.power", "cpu.frequency.effective", "cpu.frequency.requested", "fan.rpm", "gpu.temperature", "gpu.power", "disk.temperature"}
	}
	selected := func(metric string) bool {
		for _, candidate := range requested {
			if candidate == metric {
				return true
			}
		}
		return false
	}
	now := l.now().UTC()
	powerSource := l.powerSource()
	samples := []DiagnosticSample{}
	warnings := []string{}
	if selected("cpu.usage.total") || selected("cpu.usage.per_core") {
		cpuSamples, err := l.cpuSamples(now, powerSource, selected("cpu.usage.per_core"))
		if err != nil {
			warnings = append(warnings, "CPU: "+redactTechnicalText(err.Error(), 160))
		} else {
			samples = append(samples, cpuSamples...)
		}
	}
	if selected("memory.used.bytes") || selected("memory.total.bytes") {
		memorySamples, err := l.memorySamples(now, powerSource, selected("memory.used.bytes"), selected("memory.total.bytes"))
		if err != nil {
			warnings = append(warnings, "Memória: "+redactTechnicalText(err.Error(), 160))
		} else {
			samples = append(samples, memorySamples...)
		}
	}
	if selected("cpu.package.temperature") || selected("gpu.temperature") || selected("disk.temperature") || selected("fan.rpm") || selected("cpu.package.power") || selected("gpu.power") {
		hwmonSamples, hwmonWarnings := l.hwmonSamples(now, powerSource)
		samples = append(samples, hwmonSamples...)
		warnings = append(warnings, hwmonWarnings...)
		thermalSamples, thermalWarnings := l.thermalSamples(now, powerSource)
		samples = append(samples, thermalSamples...)
		warnings = append(warnings, thermalWarnings...)
	}
	if selected("cpu.frequency.effective") || selected("cpu.frequency.requested") {
		samples = append(samples, l.cpufreqSamples(now, powerSource)...)
	}
	if selected("cpu.package.power") {
		powerSamples, powerWarnings := l.powercapSamples(now, powerSource)
		samples = append(samples, powerSamples...)
		warnings = append(warnings, powerWarnings...)
	}
	if selected("disk.temperature") || selected("disk.health") {
		smartSamples, smartWarnings := l.smartSamples(ctx, now, powerSource, selected("disk.temperature"), selected("disk.health"))
		samples = append(samples, smartSamples...)
		warnings = append(warnings, smartWarnings...)
	}
	filtered := make([]DiagnosticSample, 0, len(samples)+len(requested))
	for _, metric := range requested {
		found := false
		for _, sample := range samples {
			if sample.MetricID == metric {
				filtered = append(filtered, sample)
				found = true
			}
		}
		if !found {
			filtered = append(filtered, unavailableDiagnosticSample(metric, now, powerSource, "UNSUPPORTED", "Fonte não exposta pelo hardware/SO."))
		}
	}
	capabilities := diagnosticSensorCapabilities(filtered)
	return filtered, capabilities, uniqueDiagnosticStrings(warnings), nil
}

func (l *linuxDiagnosticBackend) Events(ctx context.Context, p Plan) ([]TechnicalEvent, []string, error) {
	if l.journalctl == "" {
		return nil, nil, errDiagnosticUnsupported
	}
	system := false
	warnings := []string{}
	for _, channel := range p.Diagnostic.ApprovedChannels {
		if strings.EqualFold(channel, "System") {
			system = true
		} else {
			warnings = append(warnings, "Canal "+channel+" não existe no journal kernel do Rescue Linux.")
		}
	}
	if !system {
		return nil, warnings, errDiagnosticUnsupported
	}
	now := l.now().UTC()
	since := now.Add(-time.Duration(p.Diagnostic.LookbackHours) * time.Hour)
	commandCtx, cancel := context.WithTimeout(ctx, 15*time.Second)
	defer cancel()
	data, err := l.run(commandCtx, l.journalctl, "-k", "--no-pager", "--output=json", "--lines=256", "--since=@"+strconv.FormatInt(since.Unix(), 10), "--until=@"+strconv.FormatInt(now.Unix(), 10))
	if err != nil {
		if errors.Is(err, os.ErrPermission) {
			return nil, warnings, errDiagnosticPermission
		}
		return nil, warnings, fmt.Errorf("journalctl kernel: %w", err)
	}
	if len(data) > 4*1024*1024 {
		return nil, warnings, errors.New("resposta do journal excede 4 MiB")
	}
	events := []TechnicalEvent{}
	scanner := bufio.NewScanner(bytes.NewReader(data))
	scanner.Buffer(make([]byte, 4096), 1024*1024)
	for scanner.Scan() {
		var entry struct {
			Realtime   string `json:"__REALTIME_TIMESTAMP"`
			Message    string `json:"MESSAGE"`
			Priority   string `json:"PRIORITY"`
			Comm       string `json:"_COMM"`
			Identifier string `json:"SYSLOG_IDENTIFIER"`
		}
		if json.Unmarshal(scanner.Bytes(), &entry) != nil {
			continue
		}
		microseconds, err := strconv.ParseInt(entry.Realtime, 10, 64)
		if err != nil || microseconds <= 0 {
			continue
		}
		priority, err := strconv.Atoi(entry.Priority)
		if err != nil || priority > 4 || priority < 0 {
			continue
		}
		provider := entry.Identifier
		if provider == "" {
			provider = entry.Comm
		}
		if provider == "" {
			provider = "kernel"
		}
		provider = redactTechnicalText(provider, 100)
		message := redactTechnicalText(entry.Message, 512)
		timestamp := time.UnixMicro(microseconds).UTC()
		level := []string{"EMERGENCY", "ALERT", "CRITICAL", "ERROR", "WARNING"}[priority]
		identity := sha256.Sum256([]byte("System\x00" + timestamp.Format(time.RFC3339Nano) + "\x00" + provider + "\x00" + message))
		events = append(events, TechnicalEvent{EvidenceID: "kernel-" + hex.EncodeToString(identity[:8]), Channel: "System", EventID: "KERNEL", TimestampUTC: timestamp, Level: level, Provider: provider, Message: message})
	}
	if err := scanner.Err(); err != nil {
		return nil, warnings, err
	}
	return events, warnings, nil
}

func runDiagnosticCommand(ctx context.Context, name string, args ...string) ([]byte, error) {
	command := exec.CommandContext(ctx, name, args...)
	stdout := &diagnosticLimitedWriter{remaining: 4 * 1024 * 1024}
	stderr := &diagnosticLimitedWriter{remaining: 64 * 1024}
	command.Stdout = stdout
	command.Stderr = stderr
	if err := command.Run(); err != nil {
		return stdout.Bytes(), fmt.Errorf("%s: %w: %s", filepath.Base(name), err, redactTechnicalText(stderr.String(), 200))
	}
	return stdout.Bytes(), nil
}

type diagnosticLimitedWriter struct {
	buffer    bytes.Buffer
	remaining int
}

func (w *diagnosticLimitedWriter) Write(data []byte) (int, error) {
	if len(data) > w.remaining {
		return 0, errors.New("saída da ferramenta excede limite")
	}
	w.remaining -= len(data)
	return w.buffer.Write(data)
}
func (w *diagnosticLimitedWriter) Bytes() []byte  { return w.buffer.Bytes() }
func (w *diagnosticLimitedWriter) String() string { return w.buffer.String() }

func readDiagnosticText(path string, maximum int64) (string, error) {
	file, err := os.Open(path)
	if err != nil {
		return "", err
	}
	defer file.Close()
	data, err := io.ReadAll(io.LimitReader(file, maximum+1))
	if err != nil {
		return "", err
	}
	if int64(len(data)) > maximum {
		return "", errors.New("arquivo de diagnóstico excede limite")
	}
	return strings.TrimSpace(string(data)), nil
}

func (l *linuxDiagnosticBackend) powerSource() string {
	entries, err := os.ReadDir(filepath.Join(l.sysRoot, "class", "power_supply"))
	if err != nil {
		return "UNKNOWN"
	}
	mainsOffline, battery, batteryDischarging := false, false, false
	for _, entry := range entries {
		root := filepath.Join(l.sysRoot, "class", "power_supply", entry.Name())
		kind, err := readDiagnosticText(filepath.Join(root, "type"), 64)
		if err != nil {
			continue
		}
		switch strings.ToLower(kind) {
		case "mains", "usb", "usb_c", "usb_pd":
			online, err := readDiagnosticText(filepath.Join(root, "online"), 16)
			if err == nil && online == "1" {
				return "AC"
			}
			mainsOffline = mainsOffline || online == "0"
		case "battery":
			battery = true
			status, _ := readDiagnosticText(filepath.Join(root, "status"), 64)
			batteryDischarging = batteryDischarging || strings.EqualFold(status, "Discharging")
		}
	}
	if batteryDischarging || battery && mainsOffline {
		return "DC"
	}
	return "UNKNOWN"
}

func (l *linuxDiagnosticBackend) memoryTotal() (uint64, bool) {
	data, err := os.ReadFile(filepath.Join(l.procRoot, "meminfo"))
	if err != nil {
		return 0, false
	}
	scanner := bufio.NewScanner(bytes.NewReader(data))
	for scanner.Scan() {
		if value, ok := strings.CutPrefix(scanner.Text(), "MemTotal:"); ok {
			fields := strings.Fields(value)
			if len(fields) >= 1 {
				kb, err := strconv.ParseUint(fields[0], 10, 64)
				if err == nil && kb <= ^uint64(0)/1024 {
					return kb * 1024, true
				}
			}
		}
	}
	return 0, false
}

func newLinuxSample(metric string, value *float64, unit, source, sensorID, quality, powerSource string, at time.Time, flags []string, label string) DiagnosticSample {
	return DiagnosticSample{SchemaVersion: 1, CapturedAtUTC: at, MetricID: metric, Value: value, Unit: unit, Source: source, SensorID: sensorID, Quality: quality, PowerSource: powerSource, Flags: flags, OriginalLabel: label}
}

func unavailableDiagnosticSample(metric string, at time.Time, powerSource, quality, reason string) DiagnosticSample {
	return newLinuxSample(metric, nil, diagnosticMetricUnit(metric), "linux", "unavailable:"+metric, quality, powerSource, at, []string{}, reason)
}

func diagnosticMetricUnit(metric string) string {
	switch metric {
	case "cpu.package.temperature", "gpu.temperature", "disk.temperature":
		return "C"
	case "cpu.package.power", "gpu.power":
		return "W"
	case "cpu.frequency.effective", "cpu.frequency.requested":
		return "MHz"
	case "cpu.usage.total", "cpu.usage.per_core", "gpu.usage":
		return "%"
	case "memory.used.bytes", "memory.total.bytes", "gpu.vram.used.bytes":
		return "bytes"
	case "fan.rpm":
		return "RPM"
	case "disk.io.bytes_per_second", "network.io.bytes_per_second":
		return "bytes/s"
	case "disk.health":
		return "state"
	default:
		return ""
	}
}

func diagnosticSensorCapabilities(samples []DiagnosticSample) []SensorCapability {
	capabilities := []SensorCapability{}
	seen := map[string]bool{}
	for _, sample := range samples {
		key := sample.Source + "\x00" + sample.SensorID + "\x00" + sample.MetricID
		if seen[key] {
			continue
		}
		seen[key] = true
		available := sample.Quality != "UNSUPPORTED" && sample.Quality != "PERMISSION_DENIED" && sample.Quality != "ERROR"
		reason := ""
		if !available {
			reason = sample.OriginalLabel
		}
		label := sample.OriginalLabel
		if available || label == "" {
			label = sample.MetricID
		}
		capabilities = append(capabilities, SensorCapability{SensorID: sample.SensorID, MetricID: sample.MetricID, Label: label, Unit: sample.Unit, Source: sample.Source, Available: available, Impact: "PASSIVE", Reason: reason})
	}
	sort.Slice(capabilities, func(i, j int) bool { return capabilities[i].SensorID < capabilities[j].SensorID })
	return capabilities
}

func (l *linuxDiagnosticBackend) cpuSamples(now time.Time, powerSource string, perCore bool) ([]DiagnosticSample, error) {
	data, err := os.ReadFile(filepath.Join(l.procRoot, "stat"))
	if err != nil {
		return nil, err
	}
	current := map[string]cpuDiagnosticTimes{}
	scanner := bufio.NewScanner(bytes.NewReader(data))
	for scanner.Scan() {
		fields := strings.Fields(scanner.Text())
		if len(fields) < 5 || fields[0] != "cpu" && !strings.HasPrefix(fields[0], "cpu") {
			continue
		}
		values := make([]uint64, 0, len(fields)-1)
		valid := true
		for _, field := range fields[1:] {
			value, err := strconv.ParseUint(field, 10, 64)
			if err != nil {
				valid = false
				break
			}
			values = append(values, value)
		}
		if !valid || len(values) < 4 {
			continue
		}
		var total uint64
		for i, value := range values {
			if i < 8 {
				total += value
			}
		}
		idle := values[3]
		if len(values) > 4 {
			idle += values[4]
		}
		current[fields[0]] = cpuDiagnosticTimes{total: total, idle: idle}
	}
	if err := scanner.Err(); err != nil {
		return nil, err
	}
	samples := []DiagnosticSample{}
	for name, times := range current {
		if name != "cpu" && !perCore {
			continue
		}
		metric := "cpu.usage.total"
		if name != "cpu" {
			metric = "cpu.usage.per_core"
		}
		quality := "STALE"
		flags := []string{"BASELINE_REQUIRED"}
		var value *float64
		if previous, ok := l.cpuPrevious[name]; ok && times.total > previous.total && times.idle >= previous.idle {
			delta := times.total - previous.total
			idle := times.idle - previous.idle
			if idle <= delta {
				percentage := 100 * float64(delta-idle) / float64(delta)
				value = &percentage
				quality = "MEASURED"
				flags = []string{}
			}
		}
		samples = append(samples, newLinuxSample(metric, value, "%", "linux-procfs-stat", "proc/stat:"+name, quality, powerSource, now, flags, name))
	}
	l.cpuPrevious = current
	sort.Slice(samples, func(i, j int) bool { return samples[i].SensorID < samples[j].SensorID })
	return samples, nil
}

func (l *linuxDiagnosticBackend) memorySamples(now time.Time, powerSource string, used, total bool) ([]DiagnosticSample, error) {
	data, err := os.ReadFile(filepath.Join(l.procRoot, "meminfo"))
	if err != nil {
		return nil, err
	}
	values := map[string]uint64{}
	scanner := bufio.NewScanner(bytes.NewReader(data))
	for scanner.Scan() {
		key, rest, ok := strings.Cut(scanner.Text(), ":")
		if !ok || key != "MemTotal" && key != "MemAvailable" {
			continue
		}
		fields := strings.Fields(rest)
		if len(fields) > 0 {
			if kb, err := strconv.ParseUint(fields[0], 10, 64); err == nil && kb <= ^uint64(0)/1024 {
				values[key] = kb * 1024
			}
		}
	}
	totalBytes, hasTotal := values["MemTotal"]
	available, hasAvailable := values["MemAvailable"]
	samples := []DiagnosticSample{}
	if total && hasTotal {
		value := float64(totalBytes)
		samples = append(samples, newLinuxSample("memory.total.bytes", &value, "bytes", "linux-procfs-meminfo", "proc/meminfo:MemTotal", "MEASURED", powerSource, now, []string{}, "MemTotal"))
	}
	if used && hasTotal && hasAvailable && available <= totalBytes {
		value := float64(totalBytes - available)
		samples = append(samples, newLinuxSample("memory.used.bytes", &value, "bytes", "linux-procfs-meminfo", "proc/meminfo:MemTotal-MemAvailable", "MEASURED", powerSource, now, []string{"TOTAL_MINUS_AVAILABLE"}, "MemTotal - MemAvailable"))
	}
	return samples, scanner.Err()
}

func (l *linuxDiagnosticBackend) hwmonSamples(now time.Time, powerSource string) ([]DiagnosticSample, []string) {
	root := filepath.Join(l.sysRoot, "class", "hwmon")
	entries, err := os.ReadDir(root)
	if err != nil {
		if os.IsNotExist(err) {
			return nil, nil
		}
		return nil, []string{"hwmon: " + redactTechnicalText(err.Error(), 160)}
	}
	samples := []DiagnosticSample{}
	warnings := []string{}
	for _, entry := range entries {
		directory := filepath.Join(root, entry.Name())
		chip, _ := readDiagnosticText(filepath.Join(directory, "name"), 128)
		files, err := os.ReadDir(directory)
		if err != nil {
			warnings = append(warnings, "hwmon "+entry.Name()+": "+redactTechnicalText(err.Error(), 120))
			continue
		}
		for _, file := range files {
			name := file.Name()
			kind := ""
			var scale float64
			switch {
			case strings.HasPrefix(name, "temp") && strings.HasSuffix(name, "_input"):
				kind, scale = "temperature", 0.001
			case strings.HasPrefix(name, "fan") && strings.HasSuffix(name, "_input"):
				kind, scale = "fan.rpm", 1
			case strings.HasPrefix(name, "power") && (strings.HasSuffix(name, "_average") || strings.HasSuffix(name, "_input")):
				kind, scale = "power", 0.000001
			default:
				continue
			}
			if kind == "power" && strings.HasSuffix(name, "_input") {
				average := strings.TrimSuffix(name, "_input") + "_average"
				if _, err := os.Stat(filepath.Join(directory, average)); err == nil {
					continue
				}
			}
			raw, err := readDiagnosticText(filepath.Join(directory, name), 128)
			if err != nil {
				warnings = append(warnings, "hwmon "+entry.Name()+"/"+name+": "+redactTechnicalText(err.Error(), 100))
				continue
			}
			parsed, err := strconv.ParseFloat(raw, 64)
			if err != nil || parsed < 0 {
				continue
			}
			value := parsed * scale
			label, _ := readDiagnosticText(filepath.Join(directory, strings.SplitN(name, "_", 2)[0]+"_label"), 256)
			metric := classifyLinuxSensor(chip, label, kind)
			if metric == "" {
				continue
			}
			unit := diagnosticMetricUnit(metric)
			sensorID := "hwmon/" + entry.Name() + "/" + name
			originalLabel := strings.TrimSpace(chip + " " + label)
			samples = append(samples, newLinuxSample(metric, &value, unit, "linux-hwmon", sensorID, "MEASURED", powerSource, now, []string{}, originalLabel))
		}
	}
	return samples, warnings
}

func classifyLinuxSensor(chip, label, kind string) string {
	chip = strings.ToLower(chip)
	label = strings.ToLower(label)
	gpu := strings.Contains(chip, "amdgpu") || strings.Contains(chip, "nouveau") || strings.Contains(chip, "nvidia") || strings.Contains(chip, "i915") || strings.Contains(label, "gpu")
	disk := strings.Contains(chip, "nvme") || strings.Contains(chip, "drivetemp") || strings.Contains(label, "nvme") || strings.Contains(label, "drive")
	cpu := strings.Contains(label, "package") || strings.Contains(label, "tctl") || strings.Contains(label, "tdie") || strings.Contains(label, "ppt")
	if kind == "fan.rpm" {
		return "fan.rpm"
	}
	if gpu {
		if kind == "temperature" {
			return "gpu.temperature"
		}
		if kind == "power" {
			return "gpu.power"
		}
	}
	if disk && kind == "temperature" {
		return "disk.temperature"
	}
	if cpu && (kind == "temperature" || kind == "power") {
		return "cpu.package." + kind
	}
	return ""
}

func (l *linuxDiagnosticBackend) thermalSamples(now time.Time, powerSource string) ([]DiagnosticSample, []string) {
	root := filepath.Join(l.sysRoot, "class", "thermal")
	entries, err := os.ReadDir(root)
	if err != nil {
		return nil, nil
	}
	samples := []DiagnosticSample{}
	warnings := []string{}
	for _, entry := range entries {
		if !strings.HasPrefix(entry.Name(), "thermal_zone") {
			continue
		}
		directory := filepath.Join(root, entry.Name())
		kind, _ := readDiagnosticText(filepath.Join(directory, "type"), 128)
		metric := classifyLinuxSensor("", kind, "temperature")
		if strings.EqualFold(kind, "x86_pkg_temp") {
			metric = "cpu.package.temperature"
		}
		if metric == "" {
			continue
		}
		raw, err := readDiagnosticText(filepath.Join(directory, "temp"), 128)
		if err != nil {
			warnings = append(warnings, "thermal "+entry.Name()+": "+redactTechnicalText(err.Error(), 100))
			continue
		}
		milli, err := strconv.ParseFloat(raw, 64)
		if err != nil || milli < 0 {
			continue
		}
		value := milli / 1000
		samples = append(samples, newLinuxSample(metric, &value, "C", "linux-thermal", "thermal/"+entry.Name(), "MEASURED", powerSource, now, []string{}, kind))
	}
	return samples, warnings
}

func (l *linuxDiagnosticBackend) cpufreqSamples(now time.Time, powerSource string) []DiagnosticSample {
	paths, _ := filepath.Glob(filepath.Join(l.sysRoot, "devices", "system", "cpu", "cpu*", "cpufreq"))
	samples := []DiagnosticSample{}
	for _, metricFile := range []struct {
		metric string
		file   string
	}{{"cpu.frequency.effective", "cpuinfo_cur_freq"}, {"cpu.frequency.requested", "scaling_cur_freq"}} {
		var total float64
		count := 0
		for _, directory := range paths {
			raw, err := readDiagnosticText(filepath.Join(directory, metricFile.file), 128)
			if err != nil {
				continue
			}
			khz, err := strconv.ParseFloat(raw, 64)
			if err == nil && khz >= 0 {
				total += khz / 1000
				count++
			}
		}
		if count > 0 {
			value := total / float64(count)
			samples = append(samples, newLinuxSample(metricFile.metric, &value, "MHz", "linux-cpufreq", "cpufreq:all:"+metricFile.file, "MEASURED", powerSource, now, []string{"ARITHMETIC_MEAN", fmt.Sprintf("CPU_COUNT=%d", count)}, metricFile.file))
		}
	}
	return samples
}

func (l *linuxDiagnosticBackend) powercapSamples(now time.Time, powerSource string) ([]DiagnosticSample, []string) {
	paths, _ := filepath.Glob(filepath.Join(l.sysRoot, "class", "powercap", "*", "energy_uj"))
	samples := []DiagnosticSample{}
	warnings := []string{}
	for _, energyPath := range paths {
		directory := filepath.Dir(energyPath)
		name, _ := readDiagnosticText(filepath.Join(directory, "name"), 128)
		if !strings.HasPrefix(strings.ToLower(name), "package") {
			continue
		}
		sensorID := "powercap/" + filepath.Base(directory)
		if raw, err := readDiagnosticText(filepath.Join(directory, "power_uw"), 128); err == nil {
			if microWatts, err := strconv.ParseFloat(raw, 64); err == nil && microWatts >= 0 {
				value := microWatts / 1000000
				samples = append(samples, newLinuxSample("cpu.package.power", &value, "W", "linux-powercap", sensorID+":power_uw", "MEASURED", powerSource, now, []string{}, name))
				continue
			}
		}
		raw, err := readDiagnosticText(energyPath, 128)
		if err != nil {
			warnings = append(warnings, "powercap "+name+": "+redactTechnicalText(err.Error(), 100))
			continue
		}
		energy, err := strconv.ParseFloat(raw, 64)
		if err != nil || energy < 0 {
			continue
		}
		quality := "STALE"
		flags := []string{"BASELINE_REQUIRED"}
		var value *float64
		if previous, ok := l.energy[sensorID]; ok && now.After(previous.at) {
			delta := energy - previous.value
			if delta < 0 {
				maximumRaw, _ := readDiagnosticText(filepath.Join(directory, "max_energy_range_uj"), 128)
				maximum, _ := strconv.ParseFloat(maximumRaw, 64)
				if maximum > previous.value {
					delta = maximum - previous.value + energy
				}
			}
			if delta >= 0 {
				watts := delta / 1000000 / now.Sub(previous.at).Seconds()
				value = &watts
				quality = "MEASURED"
				flags = []string{"DERIVED_FROM_ENERGY_DELTA"}
			}
		}
		l.energy[sensorID] = energyDiagnosticReading{value: energy, at: now}
		samples = append(samples, newLinuxSample("cpu.package.power", value, "W", "linux-powercap", sensorID+":energy_uj", quality, powerSource, now, flags, name))
	}
	return samples, warnings
}

func (l *linuxDiagnosticBackend) smartSamples(ctx context.Context, now time.Time, powerSource string, temperature, health bool) ([]DiagnosticSample, []string) {
	if l.smartctl == "" {
		return nil, nil
	}
	disks, err := CollectDisks(ctx, l.fixtureDir)
	if err != nil {
		return nil, []string{"SMART: " + redactTechnicalText(err.Error(), 160)}
	}
	samples := []DiagnosticSample{}
	warnings := []string{}
	for _, disk := range disks {
		data, err := l.smartJSON(ctx, disk.Path)
		if err != nil {
			warnings = append(warnings, "SMART "+disk.ID+": "+redactTechnicalText(err.Error(), 160))
			continue
		}
		status, degrees := parseDiagnosticSmart(data)
		sensorID := "smartctl/" + disk.ID
		if temperature && degrees != nil {
			samples = append(samples, newLinuxSample("disk.temperature", degrees, "C", "smartctl", sensorID+":temperature", "MEASURED", powerSource, now, []string{}, disk.Model))
		}
		if health && status != "UNKNOWN" {
			value := 0.0
			if status == "PASSED" {
				value = 1
			}
			samples = append(samples, newLinuxSample("disk.health", &value, "state", "smartctl", sensorID+":health", "MEASURED", powerSource, now, []string{"1=PASSED", "0=FAILED"}, disk.Model))
		}
	}
	return samples, warnings
}

func (l *linuxDiagnosticBackend) smartJSON(ctx context.Context, diskPath string) ([]byte, error) {
	commandCtx, cancel := context.WithTimeout(ctx, 45*time.Second)
	defer cancel()
	data, err := l.run(commandCtx, l.smartctl, "--json", "--all", diskPath)
	if err != nil {
		var exit *exec.ExitError
		if !errors.As(err, &exit) || exit.ExitCode()&7 != 0 {
			return nil, err
		}
	}
	if len(data) == 0 || len(data) > 1024*1024 || !json.Valid(data) {
		return nil, errors.New("resposta smartctl inválida ou excessiva")
	}
	return data, nil
}

func parseDiagnosticSmart(data []byte) (string, *float64) {
	if len(data) == 0 || len(data) > 1024*1024 {
		return "UNKNOWN", nil
	}
	var document struct {
		Temperature struct {
			Current *float64 `json:"current"`
		} `json:"temperature"`
		SmartStatus struct {
			Passed *bool `json:"passed"`
			NVMe   struct {
				Value string `json:"value"`
			} `json:"nvme"`
		} `json:"smart_status"`
		NVMeHealth struct {
			Temperature     *float64 `json:"temperature"`
			CriticalWarning *int     `json:"critical_warning"`
		} `json:"nvme_smart_health_information_log"`
	}
	if json.Unmarshal(data, &document) != nil {
		return "UNKNOWN", nil
	}
	temperature := document.Temperature.Current
	if temperature == nil {
		temperature = document.NVMeHealth.Temperature
	}
	health := "UNKNOWN"
	if document.SmartStatus.Passed != nil {
		health = "FAILED"
		if *document.SmartStatus.Passed {
			health = "PASSED"
		}
	} else if document.SmartStatus.NVMe.Value != "" {
		if strings.EqualFold(document.SmartStatus.NVMe.Value, "OK") {
			health = "PASSED"
		} else {
			health = "FAILED"
		}
	} else if document.NVMeHealth.CriticalWarning != nil {
		health = "PASSED"
		if *document.NVMeHealth.CriticalWarning != 0 {
			health = "FAILED"
		}
	}
	return health, temperature
}
