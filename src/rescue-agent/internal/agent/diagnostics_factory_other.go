//go:build !linux

package agent

func newRescueDiagnosticBackend(string) diagnosticBackend {
	return unsupportedDiagnosticBackend{}
}
