package agent

import "time"

const ChunkSize = 4 * 1024 * 1024

type Partition struct {
	Name       string `json:"name"`
	Path       string `json:"path"`
	SizeBytes  int64  `json:"sizeBytes"`
	FileSystem string `json:"fileSystem"`
	MountPoint string `json:"mountPoint"`
}

type Disk struct {
	ID                  string      `json:"id"`
	Path                string      `json:"path"`
	Model               string      `json:"model"`
	Serial              string      `json:"serial"`
	SizeBytes           int64       `json:"sizeBytes"`
	LogicalSectorBytes  int         `json:"logicalSectorBytes"`
	PhysicalSectorBytes int         `json:"physicalSectorBytes"`
	Fingerprint         string      `json:"fingerprint"`
	IsSystem            bool        `json:"isSystem"`
	IsReadOnly          bool        `json:"isReadOnly"`
	Mounted             bool        `json:"mounted"`
	Health              string      `json:"health"`
	Partitions          []Partition `json:"partitions"`
	Layout              *DiskLayout `json:"layout,omitempty"`
	Offline             bool        `json:"-"` // Local WinPE state only; never part of the wire contract.
}

type Inventory struct {
	DeviceID      string    `json:"deviceId"`
	Hostname      string    `json:"hostname"`
	OS            string    `json:"os"`
	Mode          string    `json:"mode"`
	AgentVersion  string    `json:"agentVersion"`
	Capabilities  []string  `json:"capabilities"`
	Disks         []Disk    `json:"disks"`
	CapturedAtUTC time.Time `json:"capturedAtUtc"`
	Notes         []string  `json:"notes"`
}

type Plan struct {
	ID                 string             `json:"id"`
	Kind               string             `json:"kind"`
	DeviceID           string             `json:"deviceId"`
	DiskFingerprint    string             `json:"diskFingerprint"`
	DiskPath           string             `json:"diskPath"`
	DiskSizeBytes      int64              `json:"diskSizeBytes"`
	LogicalSectorBytes int                `json:"logicalSectorBytes"`
	ImageID            string             `json:"imageId"`
	Challenge          string             `json:"challenge"`
	ExpiresAtUTC       time.Time          `json:"expiresAtUtc"`
	Consent            bool               `json:"consent"`
	Clone              *CloneOptions      `json:"clone,omitempty"`
	Deployment         *DeploymentOptions `json:"deployment,omitempty"`
	StreamID           string             `json:"streamId,omitempty"`
	Format             *FormatOptions     `json:"format,omitempty"`
	Diagnostic         *DiagnosticPlan    `json:"diagnostic,omitempty"`
}

// StreamStatus is the server view of a batch clone: hashes of the batches not yet
// acknowledged by the target. Acknowledged batch bytes no longer exist on the server.
type StreamStatus struct {
	ID                 string       `json:"id"`
	State              string       `json:"state"`
	LogicalSizeBytes   int64        `json:"logicalSizeBytes"`
	LogicalSectorBytes int          `json:"logicalSectorBytes"`
	SourceFingerprint  string       `json:"sourceFingerprint"`
	Layout             *DiskLayout  `json:"layout,omitempty"`
	TotalChunks        int          `json:"totalChunks"`
	NextSequence       int          `json:"nextSequence"`
	AckedThrough       int          `json:"ackedThrough"`
	SourceStarted      bool         `json:"sourceStarted"`
	SourceComplete     bool         `json:"sourceComplete"`
	Pending            []ImageChunk `json:"pending"`
}

type SignedAssignment struct {
	Payload   []byte `json:"payload"`
	Signature []byte `json:"signature"`
}

type ImageChunk struct {
	Sequence    int    `json:"sequence"`
	OffsetBytes int64  `json:"offsetBytes"`
	SizeBytes   int    `json:"sizeBytes"`
	SHA256      string `json:"sha256"`
}

type Manifest struct {
	SchemaVersion      int          `json:"schemaVersion"`
	ID                 string       `json:"id"`
	Name               string       `json:"name"`
	State              string       `json:"state"`
	SourceDeviceID     string       `json:"sourceDeviceId"`
	SourceFingerprint  string       `json:"sourceFingerprint"`
	LogicalSizeBytes   int64        `json:"logicalSizeBytes"`
	LogicalSectorBytes int          `json:"logicalSectorBytes"`
	CreatedAtUTC       time.Time    `json:"createdAtUtc"`
	Chunks             []ImageChunk `json:"chunks"`
	Layout             *DiskLayout  `json:"layout,omitempty"`
}

type CloneOptions struct {
	Strategy              string `json:"strategy"`
	ResizePartitionNumber int    `json:"resizePartitionNumber"`
}

type DeploymentOptions struct {
	MediaID            string             `json:"mediaId"`
	ImageIndex         int                `json:"imageIndex"`
	Firmware           string             `json:"firmware"`
	RebootAfterInstall bool               `json:"rebootAfterInstall"`
	Account            *DeploymentAccount `json:"account,omitempty"`
	ToolSHA256         string             `json:"toolSha256,omitempty"`
}

// DeploymentAccount is the initial local account. Windows unattend needs the temporary
// password; Linux receives only its SHA-512-crypt hash.
type DeploymentAccount struct {
	ComputerName string `json:"computerName"`
	UserName     string `json:"userName"`
	Password     string `json:"password,omitempty"`
	PasswordHash string `json:"passwordHash,omitempty"`
	Locale       string `json:"locale"`
	TimeZone     string `json:"timeZone"`
}

type DiskLayout struct {
	TableType      string            `json:"tableType"`
	SectorSize     int               `json:"sectorSize"`
	DiskIdentifier string            `json:"diskIdentifier"`
	FirstUsableLba int64             `json:"firstUsableLba"`
	LastUsableLba  int64             `json:"lastUsableLba"`
	Partitions     []LayoutPartition `json:"partitions"`
}

type LayoutPartition struct {
	Number           int    `json:"number"`
	StartLba         int64  `json:"startLba"`
	LengthLba        int64  `json:"lengthLba"`
	Type             string `json:"type"`
	UUID             string `json:"uuid"`
	Name             string `json:"name"`
	Attributes       string `json:"attributes"`
	Bootable         bool   `json:"bootable"`
	FileSystem       string `json:"fileSystem"`
	MinimumSizeBytes *int64 `json:"minimumSizeBytes,omitempty"`
}

type RestoreReport struct {
	Strategy             string      `json:"strategy"`
	DataVerified         bool        `json:"dataVerified"`
	TableVerified        bool        `json:"tableVerified"`
	BootPayloadPreserved bool        `json:"bootPayloadPreserved"`
	BootVerified         bool        `json:"bootVerified"`
	BytesWritten         int64       `json:"bytesWritten"`
	SourceLayout         *DiskLayout `json:"sourceLayout,omitempty"`
	TargetLayout         *DiskLayout `json:"targetLayout,omitempty"`
	Warnings             []string    `json:"warnings"`
}

const (
	DiagnosticInventoryJob = "DIAG_INVENTORY_EXTENDED"
	DiagnosticSampleJob    = "DIAG_SAMPLE"
	DiagnosticPowerJob     = "DIAG_POWER_READ"
	DiagnosticEventsJob    = "DIAG_EVENT_SUMMARY"
)

type DiagnosticActionParameters struct {
	AC                  *bool `json:"ac,omitempty"`
	DC                  *bool `json:"dc,omitempty"`
	Value               *int  `json:"value,omitempty"`
	TestDurationSeconds *int  `json:"testDurationSeconds,omitempty"`
}

type DiagnosticPlan struct {
	SchemaVersion        int                         `json:"schemaVersion"`
	RunID                string                      `json:"runId"`
	SessionID            string                      `json:"sessionId"`
	Profile              string                      `json:"profile"`
	DurationSeconds      int                         `json:"durationSeconds"`
	IntervalMilliseconds int                         `json:"intervalMilliseconds"`
	MetricIDs            []string                    `json:"metricIds"`
	ApprovedChannels     []string                    `json:"approvedChannels"`
	LookbackHours        int                         `json:"lookbackHours"`
	ActionID             string                      `json:"actionId,omitempty"`
	ProposalID           string                      `json:"proposalId,omitempty"`
	Parameters           *DiagnosticActionParameters `json:"parameters,omitempty"`
}

type DiagnosticSample struct {
	SchemaVersion int       `json:"schemaVersion"`
	RunID         string    `json:"runId"`
	DeviceID      string    `json:"deviceId"`
	Sequence      int64     `json:"sequence"`
	CapturedAtUTC time.Time `json:"capturedAtUtc"`
	ElapsedMs     int64     `json:"elapsedMs"`
	MetricID      string    `json:"metricId"`
	Value         *float64  `json:"value"`
	Unit          string    `json:"unit"`
	Source        string    `json:"source"`
	SensorID      string    `json:"sensorId"`
	Quality       string    `json:"quality"`
	PowerSource   string    `json:"powerSource"`
	Flags         []string  `json:"flags"`
	OriginalLabel string    `json:"originalLabel,omitempty"`
	EvidenceID    string    `json:"evidenceId,omitempty"`
}

type DiagnosticBatch struct {
	SchemaVersion int                `json:"schemaVersion"`
	BatchID       string             `json:"batchId"`
	JobID         string             `json:"jobId"`
	RunID         string             `json:"runId"`
	DeviceID      string             `json:"deviceId"`
	Samples       []DiagnosticSample `json:"samples"`
}

type DiagnosticBatchReceipt struct {
	BatchID   string `json:"batchId"`
	Accepted  int    `json:"accepted"`
	Total     int    `json:"total"`
	Duplicate bool   `json:"duplicate"`
}

type SensorCapability struct {
	SensorID    string   `json:"sensorId"`
	MetricID    string   `json:"metricId"`
	Label       string   `json:"label"`
	Unit        string   `json:"unit"`
	Source      string   `json:"source"`
	Available   bool     `json:"available"`
	Impact      string   `json:"impact"`
	LimitSource string   `json:"limitSource,omitempty"`
	LimitValue  *float64 `json:"limitValue,omitempty"`
	Reason      string   `json:"reason,omitempty"`
}

type PowerState struct {
	ActiveSchemeGUID string   `json:"activeSchemeGuid"`
	ActiveSchemeName string   `json:"activeSchemeName"`
	PowerSource      string   `json:"powerSource"`
	CPUBoostAC       *int     `json:"cpuBoostAc"`
	CPUBoostDC       *int     `json:"cpuBoostDc"`
	CPUMinAC         *int     `json:"cpuMinAc"`
	CPUMinDC         *int     `json:"cpuMinDc"`
	CPUMaxAC         *int     `json:"cpuMaxAc"`
	CPUMaxDC         *int     `json:"cpuMaxDc"`
	BoostSupported   bool     `json:"boostSupported"`
	Warnings         []string `json:"warnings"`
}

type TechnicalEvent struct {
	EvidenceID   string    `json:"evidenceId"`
	Channel      string    `json:"channel"`
	EventID      string    `json:"eventId"`
	TimestampUTC time.Time `json:"timestampUtc"`
	Level        string    `json:"level"`
	Provider     string    `json:"provider"`
	Message      string    `json:"message"`
}

type DiagnosticStorageHealth struct {
	DiskID       string   `json:"diskId"`
	Model        string   `json:"model"`
	Health       string   `json:"health"`
	TemperatureC *float64 `json:"temperatureC,omitempty"`
	Source       string   `json:"source"`
}

type DiagnosticInventory struct {
	DeviceID         string                    `json:"deviceId"`
	Hostname         string                    `json:"hostname"`
	OS               string                    `json:"os"`
	Mode             string                    `json:"mode"`
	Architecture     string                    `json:"architecture"`
	Manufacturer     string                    `json:"manufacturer,omitempty"`
	Model            string                    `json:"model,omitempty"`
	Firmware         string                    `json:"firmware,omitempty"`
	BIOSVersion      string                    `json:"biosVersion,omitempty"`
	CPUModel         string                    `json:"cpuModel,omitempty"`
	LogicalCPUs      int                       `json:"logicalCpus"`
	MemoryTotalBytes *uint64                   `json:"memoryTotalBytes,omitempty"`
	UptimeSeconds    *float64                  `json:"uptimeSeconds,omitempty"`
	DMI              map[string]string         `json:"dmi,omitempty"`
	Disks            []Disk                    `json:"disks,omitempty"`
	Storage          []DiagnosticStorageHealth `json:"storage,omitempty"`
	Limitations      []string                  `json:"limitations"`
}

type DiagnosticResult struct {
	SchemaVersion      int                  `json:"schemaVersion"`
	RunID              string               `json:"runId"`
	Outcome            string               `json:"outcome"`
	Inventory          *DiagnosticInventory `json:"inventory,omitempty"`
	Power              *PowerState          `json:"power,omitempty"`
	SensorCapabilities []SensorCapability   `json:"sensorCapabilities,omitempty"`
	Events             []TechnicalEvent     `json:"events,omitempty"`
	Warnings           []string             `json:"warnings"`
	Limitations        []string             `json:"limitations"`
}
