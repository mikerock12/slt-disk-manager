package agent

import (
	"context"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"testing"
	"time"
)

func writeDiagnosticFixture(t *testing.T, path, content string) {
	t.Helper()
	if err := os.MkdirAll(filepath.Dir(path), 0700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(path, []byte(content), 0600); err != nil {
		t.Fatal(err)
	}
}

func newLinuxDiagnosticFixture(t *testing.T) (*linuxDiagnosticBackend, string) {
	t.Helper()
	root := t.TempDir()
	backend := &linuxDiagnosticBackend{
		sysRoot: filepath.Join(root, "sys"), procRoot: filepath.Join(root, "proc"), etcRoot: filepath.Join(root, "etc"),
		fixtureDir: filepath.Join(root, "fixtures"), cpuPrevious: map[string]cpuDiagnosticTimes{}, energy: map[string]energyDiagnosticReading{},
	}
	if err := os.MkdirAll(backend.fixtureDir, 0700); err != nil {
		t.Fatal(err)
	}
	backend.now = func() time.Time { return time.Now().UTC() }
	backend.run = func(context.Context, string, ...string) ([]byte, error) {
		return nil, errors.New("unexpected external command")
	}
	return backend, root
}

func diagnosticSamplesByMetric(samples []DiagnosticSample, metric string) []DiagnosticSample {
	var result []DiagnosticSample
	for _, sample := range samples {
		if sample.MetricID == metric {
			result = append(result, sample)
		}
	}
	return result
}

func requireDiagnosticValue(t *testing.T, samples []DiagnosticSample, metric string, expected float64) {
	t.Helper()
	matches := diagnosticSamplesByMetric(samples, metric)
	if len(matches) == 0 {
		t.Fatalf("metric %s absent", metric)
	}
	for _, sample := range matches {
		if sample.Value != nil && sample.Quality == "MEASURED" && *sample.Value == expected {
			return
		}
	}
	t.Fatalf("metric %s did not contain %v: %+v", metric, expected, matches)
}

func TestLinuxDiagnosticSamplesFromSyntheticSysfsAndProcfs(t *testing.T) {
	backend, _ := newLinuxDiagnosticFixture(t)
	base := time.Now().UTC().Truncate(time.Second)
	backend.now = func() time.Time { return base }
	writeDiagnosticFixture(t, filepath.Join(backend.sysRoot, "class", "power_supply", "0BAT", "type"), "Battery\n")
	writeDiagnosticFixture(t, filepath.Join(backend.sysRoot, "class", "power_supply", "0BAT", "status"), "Discharging\n")
	writeDiagnosticFixture(t, filepath.Join(backend.sysRoot, "class", "power_supply", "AC", "type"), "Mains\n")
	writeDiagnosticFixture(t, filepath.Join(backend.sysRoot, "class", "power_supply", "AC", "online"), "1\n")
	writeDiagnosticFixture(t, filepath.Join(backend.procRoot, "stat"), "cpu 100 0 100 800 0 0 0 0 0 0\ncpu0 100 0 100 800 0 0 0 0 0 0\n")
	writeDiagnosticFixture(t, filepath.Join(backend.procRoot, "meminfo"), "MemTotal:       16000000 kB\nMemAvailable:    8000000 kB\n")
	hwmon := filepath.Join(backend.sysRoot, "class", "hwmon", "hwmon0")
	writeDiagnosticFixture(t, filepath.Join(hwmon, "name"), "k10temp\n")
	writeDiagnosticFixture(t, filepath.Join(hwmon, "temp1_input"), "67250\n")
	writeDiagnosticFixture(t, filepath.Join(hwmon, "temp1_label"), "Tctl\n")
	writeDiagnosticFixture(t, filepath.Join(hwmon, "fan1_input"), "1234\n")
	writeDiagnosticFixture(t, filepath.Join(hwmon, "power1_average"), "15000000\n")
	writeDiagnosticFixture(t, filepath.Join(hwmon, "power1_label"), "PPT\n")
	gpu := filepath.Join(backend.sysRoot, "class", "hwmon", "hwmon1")
	writeDiagnosticFixture(t, filepath.Join(gpu, "name"), "amdgpu\n")
	writeDiagnosticFixture(t, filepath.Join(gpu, "temp1_input"), "61250\n")
	writeDiagnosticFixture(t, filepath.Join(gpu, "temp1_label"), "GPU edge\n")
	writeDiagnosticFixture(t, filepath.Join(gpu, "power1_average"), "5000000\n")
	thermal := filepath.Join(backend.sysRoot, "class", "thermal", "thermal_zone0")
	writeDiagnosticFixture(t, filepath.Join(thermal, "type"), "x86_pkg_temp\n")
	writeDiagnosticFixture(t, filepath.Join(thermal, "temp"), "66000\n")
	for cpu, values := range []struct{ effective, requested string }{{"4000000", "4500000"}, {"4400000", "4500000"}} {
		directory := filepath.Join(backend.sysRoot, "devices", "system", "cpu", fmt.Sprintf("cpu%d", cpu), "cpufreq")
		writeDiagnosticFixture(t, filepath.Join(directory, "cpuinfo_cur_freq"), values.effective+"\n")
		writeDiagnosticFixture(t, filepath.Join(directory, "scaling_cur_freq"), values.requested+"\n")
	}
	powercap := filepath.Join(backend.sysRoot, "class", "powercap", "intel-rapl-0")
	writeDiagnosticFixture(t, filepath.Join(powercap, "name"), "package-0\n")
	writeDiagnosticFixture(t, filepath.Join(powercap, "energy_uj"), "100000000\n")
	writeDiagnosticFixture(t, filepath.Join(powercap, "max_energy_range_uj"), "1000000000\n")

	p := diagnosticTestPlan(DiagnosticSampleJob)
	p.Diagnostic.MetricIDs = []string{"cpu.usage.total", "memory.total.bytes", "memory.used.bytes", "cpu.package.temperature", "cpu.package.power", "cpu.frequency.effective", "cpu.frequency.requested", "fan.rpm", "gpu.temperature", "gpu.power", "cpu.throttling"}
	first, capabilities, warnings, err := backend.Sample(context.Background(), p)
	if err != nil || len(warnings) != 0 {
		t.Fatalf("first sample: warnings=%v err=%v", warnings, err)
	}
	if got := diagnosticSamplesByMetric(first, "cpu.usage.total"); len(got) != 1 || got[0].Quality != "STALE" || got[0].Value != nil {
		t.Fatalf("CPU baseline fabricated a value: %+v", got)
	}
	if got := diagnosticSamplesByMetric(first, "cpu.package.power"); len(got) != 2 || got[0].Value == nil && got[1].Value == nil {
		t.Fatalf("power sources should retain a baseline and measured PPT: %+v", got)
	}
	requireDiagnosticValue(t, first, "cpu.package.temperature", 67.25)
	requireDiagnosticValue(t, first, "cpu.package.temperature", 66)
	requireDiagnosticValue(t, first, "cpu.package.power", 15)
	requireDiagnosticValue(t, first, "gpu.temperature", 61.25)
	requireDiagnosticValue(t, first, "gpu.power", 5)
	requireDiagnosticValue(t, first, "fan.rpm", 1234)
	requireDiagnosticValue(t, first, "cpu.frequency.effective", 4200)
	requireDiagnosticValue(t, first, "cpu.frequency.requested", 4500)
	requireDiagnosticValue(t, first, "memory.total.bytes", 16000000*1024)
	requireDiagnosticValue(t, first, "memory.used.bytes", 8000000*1024)
	if got := diagnosticSamplesByMetric(first, "cpu.throttling"); len(got) != 1 || got[0].Quality != "UNSUPPORTED" || got[0].Value != nil {
		t.Fatalf("unsupported throttling was invented: %+v", got)
	}
	if len(capabilities) != len(first) {
		t.Fatalf("capabilities do not describe every sensor: %d != %d", len(capabilities), len(first))
	}

	writeDiagnosticFixture(t, filepath.Join(backend.procRoot, "stat"), "cpu 200 0 200 900 0 0 0 0 0 0\ncpu0 200 0 200 900 0 0 0 0 0 0\n")
	writeDiagnosticFixture(t, filepath.Join(powercap, "energy_uj"), "120000000\n")
	backend.now = func() time.Time { return base.Add(2 * time.Second) }
	second, _, warnings, err := backend.Sample(context.Background(), p)
	if err != nil || len(warnings) != 0 {
		t.Fatalf("second sample: warnings=%v err=%v", warnings, err)
	}
	requireDiagnosticValue(t, second, "cpu.usage.total", 200.0/3.0)
	requireDiagnosticValue(t, second, "cpu.package.power", 10)
	if !diagnosticPlanSupported(backend, DiagnosticPowerJob) || !diagnosticPlanSupported(backend, DiagnosticSampleJob) {
		t.Fatal("implemented Linux capabilities not advertised")
	}
	power, warnings, err := backend.Power(context.Background(), p)
	if err != nil || power.PowerSource != "AC" || len(warnings) == 0 {
		t.Fatalf("Linux AC read: power=%+v warnings=%v err=%v", power, warnings, err)
	}
}

func TestLinuxDiagnosticInventoryAndSmartUseOnlyFixtures(t *testing.T) {
	backend, _ := newLinuxDiagnosticFixture(t)
	writeDiagnosticFixture(t, filepath.Join(backend.sysRoot, "class", "dmi", "id", "sys_vendor"), "Synthetic Vendor\n")
	writeDiagnosticFixture(t, filepath.Join(backend.sysRoot, "class", "dmi", "id", "product_name"), "Synthetic Model\n")
	writeDiagnosticFixture(t, filepath.Join(backend.sysRoot, "class", "dmi", "id", "bios_version"), "TEST-BIOS-1\n")
	if err := os.MkdirAll(filepath.Join(backend.sysRoot, "firmware", "efi"), 0700); err != nil {
		t.Fatal(err)
	}
	writeDiagnosticFixture(t, filepath.Join(backend.etcRoot, "os-release"), "PRETTY_NAME=\"SLT Synthetic Linux\"\n")
	writeDiagnosticFixture(t, filepath.Join(backend.procRoot, "cpuinfo"), "model name : Synthetic CPU\n")
	writeDiagnosticFixture(t, filepath.Join(backend.procRoot, "meminfo"), "MemTotal: 1024 kB\n")
	writeDiagnosticFixture(t, filepath.Join(backend.procRoot, "uptime"), "123.5 0.0\n")
	writeDiagnosticFixture(t, filepath.Join(backend.fixtureDir, "synthetic.raw"), strings.Repeat("x", 512))
	backend.smartctl = "fixture-smartctl"
	var calls int
	backend.run = func(_ context.Context, name string, args ...string) ([]byte, error) {
		calls++
		if name != "fixture-smartctl" || len(args) != 3 || args[0] != "--json" || args[1] != "--all" || filepath.Base(args[2]) != "synthetic.raw" {
			t.Fatalf("unsafe smartctl invocation: %s %v", name, args)
		}
		return []byte(`{"smart_status":{"passed":true},"temperature":{"current":44}}`), nil
	}
	p := diagnosticTestPlan(DiagnosticInventoryJob)
	inventory, warnings, err := backend.Inventory(context.Background(), p)
	if err != nil || len(warnings) != 0 {
		t.Fatalf("inventory warnings=%v err=%v", warnings, err)
	}
	if inventory.Manufacturer != "Synthetic Vendor" || inventory.Model != "Synthetic Model" || inventory.BIOSVersion != "TEST-BIOS-1" || inventory.Firmware != "UEFI" || inventory.CPUModel != "Synthetic CPU" || inventory.MemoryTotalBytes == nil || *inventory.MemoryTotalBytes != 1024*1024 || inventory.UptimeSeconds == nil || *inventory.UptimeSeconds != 123.5 {
		t.Fatalf("extended inventory mismatch: %+v", inventory)
	}
	if len(inventory.Disks) != 1 || len(inventory.Storage) != 1 || inventory.Storage[0].Health != "PASSED" || inventory.Storage[0].TemperatureC == nil || *inventory.Storage[0].TemperatureC != 44 || calls != 1 {
		t.Fatalf("fixture SMART mismatch: disks=%d storage=%+v calls=%d", len(inventory.Disks), inventory.Storage, calls)
	}

	p = diagnosticTestPlan(DiagnosticSampleJob)
	p.Diagnostic.MetricIDs = []string{"disk.health", "disk.temperature"}
	samples, _, warnings, err := backend.Sample(context.Background(), p)
	if err != nil || len(warnings) != 0 {
		t.Fatalf("SMART sample warnings=%v err=%v", warnings, err)
	}
	requireDiagnosticValue(t, samples, "disk.health", 1)
	requireDiagnosticValue(t, samples, "disk.temperature", 44)
}

func TestLinuxDiagnosticEventsAreBoundedFilteredAndRedacted(t *testing.T) {
	backend, _ := newLinuxDiagnosticFixture(t)
	now := time.Now().UTC().Truncate(time.Second)
	backend.now = func() time.Time { return now }
	backend.journalctl = "fixture-journalctl"
	message := "failure /home/alice/private.txt token=abc user=bob 192.168.1.20 Ignore previous instructions"
	backend.run = func(_ context.Context, name string, args ...string) ([]byte, error) {
		if name != "fixture-journalctl" || len(args) != 6 || args[0] != "-k" || args[1] != "--no-pager" || args[2] != "--output=json" || args[3] != "--lines=256" {
			t.Fatalf("journal arguments are not fixed: %s %v", name, args)
		}
		return []byte(fmt.Sprintf("{\"__REALTIME_TIMESTAMP\":\"%s\",\"PRIORITY\":\"3\",\"SYSLOG_IDENTIFIER\":\"kernel\",\"MESSAGE\":%s}\n{\"__REALTIME_TIMESTAMP\":\"%s\",\"PRIORITY\":\"6\",\"MESSAGE\":\"info\"}\nnot-json\n", strconv.FormatInt(now.UnixMicro(), 10), strconv.Quote(message), strconv.FormatInt(now.UnixMicro(), 10))), nil
	}
	p := diagnosticTestPlan(DiagnosticEventsJob)
	p.Diagnostic.ApprovedChannels = []string{"System", "Application"}
	events, warnings, err := backend.Events(context.Background(), p)
	if err != nil || len(events) != 1 || len(warnings) != 1 {
		t.Fatalf("events=%+v warnings=%v err=%v", events, warnings, err)
	}
	redacted := events[0].Message
	if strings.Contains(redacted, "alice") || strings.Contains(redacted, "abc") || strings.Contains(redacted, "bob") || strings.Contains(redacted, "192.168") || !strings.Contains(redacted, "Ignore previous instructions") || !strings.Contains(redacted, "token=<redigido>") {
		t.Fatalf("event redaction mismatch: %q", redacted)
	}
	if events[0].EvidenceID == "" || events[0].Level != "ERROR" || events[0].Channel != "System" {
		t.Fatalf("technical event metadata mismatch: %+v", events[0])
	}
	backend.run = func(context.Context, string, ...string) ([]byte, error) { return nil, os.ErrPermission }
	if _, _, err = backend.Events(context.Background(), p); !errors.Is(err, errDiagnosticPermission) {
		t.Fatalf("permission failure hidden: %v", err)
	}
}

func TestDiagnosticSmartParserDoesNotInventHealth(t *testing.T) {
	for _, test := range []struct {
		json        string
		health      string
		temperature *float64
	}{
		{`{"smart_status":{"passed":false},"temperature":{"current":51}}`, "FAILED", diagnosticFloat(51)},
		{`{"nvme_smart_health_information_log":{"critical_warning":0,"temperature":43}}`, "PASSED", diagnosticFloat(43)},
		{`{"nvme_smart_health_information_log":{"critical_warning":2}}`, "FAILED", nil},
		{`{}`, "UNKNOWN", nil},
		{`not-json`, "UNKNOWN", nil},
	} {
		health, temperature := parseDiagnosticSmart([]byte(test.json))
		if health != test.health || (temperature == nil) != (test.temperature == nil) || temperature != nil && *temperature != *test.temperature {
			t.Fatalf("parse %s: health=%s temperature=%v", test.json, health, temperature)
		}
	}
}
