//go:build !windows

package agent

func winPEPowerSource() (string, error) {
	return "", errDiagnosticUnsupported
}

func winPEMemoryTotal() (uint64, error) {
	return 0, errDiagnosticUnsupported
}
