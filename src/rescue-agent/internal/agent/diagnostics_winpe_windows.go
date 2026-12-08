//go:build windows

package agent

import (
	"errors"
	"unsafe"
)

type winPESystemPowerStatus struct {
	ACLineStatus        byte
	BatteryFlag         byte
	BatteryLifePercent  byte
	Reserved            byte
	BatteryLifeTime     uint32
	BatteryFullLifeTime uint32
}

func winPEPowerSource() (string, error) {
	var status winPESystemPowerStatus
	ok, _, callErr := peKernel.NewProc("GetSystemPowerStatus").Call(uintptr(unsafe.Pointer(&status)))
	if ok == 0 {
		return "", peError("GetSystemPowerStatus", callErr)
	}
	switch status.ACLineStatus {
	case 0:
		return "DC", nil
	case 1:
		return "AC", nil
	default:
		return "UNKNOWN", nil
	}
}

type winPEMemoryStatus struct {
	Length            uint32
	MemoryLoad        uint32
	TotalPhysical     uint64
	AvailablePhysical uint64
	TotalPageFile     uint64
	AvailablePageFile uint64
	TotalVirtual      uint64
	AvailableVirtual  uint64
	AvailableExtended uint64
}

func winPEMemoryTotal() (uint64, error) {
	status := winPEMemoryStatus{Length: uint32(unsafe.Sizeof(winPEMemoryStatus{}))}
	ok, _, callErr := peKernel.NewProc("GlobalMemoryStatusEx").Call(uintptr(unsafe.Pointer(&status)))
	if ok == 0 {
		return 0, peError("GlobalMemoryStatusEx", callErr)
	}
	if status.TotalPhysical == 0 {
		return 0, errors.New("WinPE retornou memória física zero")
	}
	return status.TotalPhysical, nil
}
