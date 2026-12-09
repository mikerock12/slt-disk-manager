//go:build linux

package agent

func newRescueDiagnosticBackend(fixtureDir string) diagnosticBackend {
	return newLinuxDiagnosticBackend(fixtureDir)
}
