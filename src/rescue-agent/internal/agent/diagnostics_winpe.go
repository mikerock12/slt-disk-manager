package agent

import (
	"context"
	"os"
	"runtime"
)

type winPEDiagnosticBackend struct {
	platform  winPEPlatform
	firmware  string
	protected []string
	power     func() (string, error)
}

func newWinPEDiagnosticBackend(platform winPEPlatform, firmware string, protected []string) *winPEDiagnosticBackend {
	return &winPEDiagnosticBackend{platform: platform, firmware: firmware, protected: protected, power: winPEPowerSource}
}

func (w *winPEDiagnosticBackend) Capabilities() []string {
	return []string{DiagnosticInventoryJob, DiagnosticPowerJob}
}

func (w *winPEDiagnosticBackend) Inventory(ctx context.Context, p Plan) (*DiagnosticInventory, []string, error) {
	hostname, _ := os.Hostname()
	firmware, err := w.platform.Check(ctx)
	if err != nil {
		return nil, nil, err
	}
	inventory := &DiagnosticInventory{
		DeviceID: p.DeviceID, Hostname: hostname, OS: "Windows PE AMD64", Mode: "WINPE", Architecture: runtime.GOARCH,
		Firmware: firmware, LogicalCPUs: runtime.NumCPU(),
		Limitations: []string{"WinPE não expõe neste agente DMI/BIOS detalhado, modelo de CPU, sensores ou drivers do Windows instalado."},
	}
	if total, err := winPEMemoryTotal(); err == nil {
		inventory.MemoryTotalBytes = &total
	} else {
		inventory.Limitations = append(inventory.Limitations, "Memória física total indisponível pela API do WinPE.")
	}
	disks, err := w.platform.Disks(ctx, w.protected)
	if err != nil {
		return inventory, []string{"Inventário de discos WinPE indisponível: " + redactTechnicalText(err.Error(), 200)}, nil
	}
	inventory.Disks = disks
	return inventory, []string{}, nil
}

func (w *winPEDiagnosticBackend) Power(context.Context, Plan) (*PowerState, []string, error) {
	source, err := w.power()
	if err != nil {
		return nil, nil, err
	}
	warnings := []string{"WinPE informa somente AC/DC pela API atual; plano, boost e mínimo/máximo de CPU não foram lidos nem alterados."}
	return &PowerState{PowerSource: source, BoostSupported: false, Warnings: append([]string(nil), warnings...)}, warnings, nil
}

func (w *winPEDiagnosticBackend) Sample(context.Context, Plan) ([]DiagnosticSample, []SensorCapability, []string, error) {
	return nil, nil, nil, errDiagnosticUnsupported
}

func (w *winPEDiagnosticBackend) Events(context.Context, Plan) ([]TechnicalEvent, []string, error) {
	return nil, nil, errDiagnosticUnsupported
}
