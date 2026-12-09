# Contrato de diagnóstico remoto e IA v1

Este documento complementa `04-protocol.md`. JSON camelCase, UTC ISO-8601 e enums em maiúsculas. Todos os IDs são GUID, exceto IDs estáveis de métricas/sensores. Campos novos são opcionais no plano legado; agentes antigos nunca recebem `DIAG_*`.

## Sessões e credenciais

`AiDiagnosticSession`: `id`, `operator`, `purpose`, `consent`, `deviceIds`, `scopes`, `createdAtUtc`, `expiresAtUtc`, `revokedAtUtc?`, `lastAuthenticatedAtUtc?`, `dataPolicy`, `integration`, `credentialHash`, `status`.

Escopos: `inventory:read`, `power:read`, `sensors:read`, `diagnostics:run`, `jobs:read`, `jobs:cancel`, `metrics:read`, `processes:read`, `events:read`, `findings:read`, `actions:propose`, `reports:read`. Ação efetiva nunca é escopo AI. Padrão: um dispositivo, 60 minutos, leitura e diagnóstico leve. TTL máximo: 8 horas.

`POST /api/v1/diagnostics/sessions` cria e devolve `{session, credential, credentialDelivery}` uma vez. O segredo não aparece em listagens. Revogação: `POST /api/v1/diagnostics/sessions/{id}/revoke`; renovação: `/renew`. O Bridge recebe Bearer por arquivo protegido, nunca por argv.

Autenticação `/ai/v1`: Bearer `sltai_` + 64 hex, somente loopback e Host local. Token admin é rejeitado. Toda rota deriva a sessão do hash do token; IDs da URL não substituem essa autorização.

## Plano assinado

`JobPlan` ganha `diagnostic?: DiagnosticPlan`. Os campos legados de disco ficam vazios/zero em diagnóstico. `consent=true`, `deviceId` obrigatório e validade nunca superior a 24 horas.

`DiagnosticPlan`:

- `schemaVersion=1`, `runId`, `sessionId`, `profile`;
- `durationSeconds` (1–1800), `intervalMilliseconds` (250–60000);
- `metricIds: string[]`, `approvedChannels: string[]`, `lookbackHours` (1–168);
- `actionId?`, `proposalId?`, `parameters?: DiagnosticActionParameters`.

`DiagnosticActionParameters`: somente `ac: bool?`, `dc: bool?`, `value: int?`, `testDurationSeconds: int?`. Não há argumentos livres.

Kinds e capacidades homônimas:

- `DIAG_INVENTORY_EXTENDED`: inventário CIM/DMI, SO, firmware, CPU, GPU, RAM, drivers e limitações;
- `DIAG_SAMPLE`: amostras passivas e capacidades de sensores;
- `DIAG_POWER_READ`: plano, AC/DC e parâmetros disponíveis;
- `DIAG_PROCESS_SUMMARY`: nome, PID, CPU/memória/IO agregados, sem linha de comando ou caminho;
- `DIAG_EVENT_SUMMARY`: canais aprovados, intervalo e campos técnicos sanitizados;
- `DIAG_GPU_SAMPLE`: consulta GPU separada, com impacto declarado;
- `DIAG_POWER_APPLY` e `DIAG_POWER_ROLLBACK`: somente Windows, proposta aprovada e journal.

Perfis: `general_health`, `thermal_idle`, `power_efficiency`, `gpu_idle`, `performance`, `stability`, `storage_health`, `custom_readonly`. Um run ativo por dispositivo, até quatro globalmente. Jobs de disco, boot ou implantação são incompatíveis e têm prioridade.

## Amostras

`DiagnosticSample`: `schemaVersion`, `runId`, `deviceId`, `sequence`, `capturedAtUtc`, `elapsedMs`, `metricId`, `value: number|null`, `unit`, `source`, `sensorId`, `quality`, `powerSource`, `flags`, `originalLabel?`.

Qualidades: `MEASURED`, `ESTIMATED`, `UNSUPPORTED`, `PERMISSION_DENIED`, `ERROR`, `STALE`. `value=null` para ausência. NaN/Infinity são inválidos. Unidades normalizadas incluem `C`, `W`, `MHz`, `%`, `RPM`, `bytes`, `bytes/s`, `V`, `A`, `Wh`.

O agente envia `POST /agent/v1/jobs/{id}/diagnostics/samples` com `DiagnosticBatch`: `schemaVersion`, `batchId`, `jobId`, `runId`, `deviceId`, `samples`. Limite de 256 amostras/1 MiB por lote. `batchId` é idempotente; reenvio idêntico retorna o mesmo recibo, divergência é rejeitada. Sequências são por run, únicas e não negativas; lotes podem chegar fora de ordem. O Controller confirma dispositivo pelo certificado e vincula job/run/sessão antes de persistir.

`POST /agent/v1/jobs/{id}/result` mantém o envelope legado. Em `DIAG_*`, `details` contém `DiagnosticResult`: `schemaVersion`, `runId`, `outcome` (`COMPLETED`, `PARTIAL`, `UNSUPPORTED`, `PERMISSION_DENIED`, `FAILED`), `inventory?`, `power?`, `sensorCapabilities?`, `processes?`, `events?`, `action?`, `warnings`, `limitations`. O sucesso HTTP do job significa execução do contrato, não disponibilidade de todos os sensores.

## Rotas AI e ferramentas

- `GET /ai/v1/session` → `slt_session_info`;
- `GET /ai/v1/devices` → `slt_list_devices`;
- `GET /ai/v1/devices/{id}/inventory` → `slt_get_inventory` (despacha inventário estendido quando necessário);
- `GET /ai/v1/devices/{id}/power` → `slt_get_power_state`;
- `GET /ai/v1/devices/{id}/sensors` → `slt_get_sensor_capabilities`;
- `POST /ai/v1/runs` → `slt_start_diagnostics`;
- `GET /ai/v1/jobs/{id}` e `POST .../cancel` → `slt_get_job`/`slt_cancel_job`;
- `GET /ai/v1/runs/{id}/metrics` → `slt_query_metrics`;
- `POST /ai/v1/devices/{id}/processes` → `slt_get_process_summary`;
- `POST /ai/v1/devices/{id}/events` → `slt_get_event_summary`;
- `GET /ai/v1/runs/{id}/findings` → `slt_get_findings`;
- `POST /ai/v1/proposals` → `slt_propose_action`;
- `GET /ai/v1/proposals/{id}` → `slt_get_action_status`;
- `GET /ai/v1/runs/{id}/report` → `slt_get_report`.

Todas as respostas de ferramenta têm `schemaVersion`, `requestId`, `status`, `data`, `warnings`, `error`, `evidenceIds`. CLI retorna o mesmo envelope. MCP `tools/list` fornece JSON Schema com `additionalProperties=false`; `tools/call` devolve `structuredContent` e texto JSON equivalente. Não existem ferramentas de shell, arquivos genéricos, aprovação, download ou credencial administrativa.

## Propostas e aprovação

`DiagnosticProposal`: `id`, `sessionId`, `deviceId`, `runId?`, `actionId`, `parameters`, `reason`, `evidenceIds`, `state`, `createdAtUtc`, `expiresAtUtc`, `payloadHash`, `jobId?`, `before?`, `after?`, `rollbackState?`, `error?`.

Ações iniciais: `cpu_boost_disable`, `cpu_boost_restore`, `cpu_min_state_set`, `cpu_max_state_set`, `power_plan_test_activate`. `PROPOSED` torna-se `AWAITING_APPROVAL`; somente `POST /api/v1/diagnostics/proposals/{id}/approve` com `challenge` e `payloadHash` enfileira. Edição invalida a aprovação. Rejeição/cancelamento/revogação/timeout nunca declaram rollback concluído antes do recibo do agente.

Estados incluem `PROPOSED`, `AWAITING_APPROVAL`, `APPROVED`, `QUEUED`, `RUNNING`, `ROLLBACK_PENDING`, `ROLLED_BACK`, `COMPLETED`, `REJECTED`, `EXPIRED`, `CANCELLED`, `FAILED`, `INTERRUPTED`, `ROLLBACK_REQUIRED`, `ROLLBACK_FAILED`.

## Relatórios e retenção

Relatório contém equipamento pseudonimizado, fontes/cobertura, amostras/agregados, eventos e evidências, findings, propostas/A-B-A, rollback, limitações e recomendações. Formatos: JSON, CSV e HTML autocontido escapado. Retenção inicial: amostras 7 dias, runs/relatórios 90 dias, auditoria 180 dias; 100 MiB/run e 2 GiB total. Dados operacionais não integram backup de código.
