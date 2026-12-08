# SLT Disk Manager — Diagnóstico remoto inteligente e integração universal com agentes de IA

**Especificação estrutural e roteiro de implementação ponta a ponta**  
**Data:** 07/12/2026 | **Projeto:** Smells Like Tech Informática  
**Repositório:** https://github.com/mikerock12/slt-disk-manager  
**Destino sugerido no repositório:** `docs/SLT_DIAGNOSTICO_REMOTO_IA_MCP.md`  
**Estado deste documento:** proposta de implementação, não funcionalidade já entregue.

## 0. Missão do agente implementador

Implemente integralmente o módulo de diagnóstico remoto de hardware e software, com acesso controlado por ferramentas interoperáveis com Codex, Claude Code, Gemini CLI, Grok e quaisquer outros agentes que suportem MCP, execução de CLI ou ferramentas externas. A solução deve operar também sem IA, sem internet e sem assinatura de fornecedor de modelos. O cenário inicial é o diagnóstico térmico de um Acer Nitro 5 AN515-45 (N20C1) em repouso, mas a arquitetura é genérica para desktops, notebooks e servidores.

Não entregue somente documentação, mockups, scripts avulsos ou interfaces vazias. Integre a solução ao Controller, ao cliente Windows, ao Rescue quando compatível, ao painel WPF, ao instalador, aos testes e à documentação de operação. Use ferramentas e versões compatíveis com o repositório atual. Resolva problemas de integração de ponta a ponta; não invente evidência de testes físicos. Não dependa de um modelo de IA para funcionar.

Leia `AGENTS.md`, `contexto.md`, `SLT_Disk_Manager_Especificacao_Tecnica.md`, `docs/04-protocol.md`, `docs/STATUS.md`, `docs/PENDENCIAS.md` e ADRs antes de alterar código. Faça `git status`, identifique branch, versão, diferenças locais e HEAD. Preserve trabalho alheio e os mecanismos de segurança existentes. O PC de desenvolvimento pode ser o servidor real: não reinicie, instale serviços, altere firewall ou execute testes destrutivos nele. Use VMs descartáveis, portas e bancos isolados.

## 1. Base real consultada e decisão arquitetural

A leitura do README, AGENTS.md, documentação de protocolo e árvore da `main` do repositório identificou:

- versão documentada 0.1.0 beta.8 de laboratório; verificar `VERSION` e HEAD antes de definir a próxima versão;
- Controller ASP.NET Core/.NET 10, SQLite WAL, painel WPF, agente Windows e Rescue em Go;
- comunicação HTTPS JSON com polling de jobs, servidor em IP privado explícito, allowlist CIDR, API administrativa loopback com token, pin SHA-256, CSR, certificados individuais mTLS e revogação;
- descoberta LAN e código de pareamento de oito dígitos; descoberta não concede confiança;
- jobs tipados, planos assinados, validade, consentimento, confirmação contextual, ledger anti-replay, cancelamento, histórico e auditoria encadeada;
- regra explícita em `AGENTS.md`: **nada de shell remoto genérico**;
- sem homologação física declarada no README consultado; não herdar homologação dos módulos existentes.

**Decisão:** o agente SLT já instalado é o canal administrativo. Não instalar OpenSSH, abrir porta 22, expor PowerShell ou conceder root/SYSTEM irrestrito à IA. O agente local pode executar operações tipadas com privilégio adequado, mas a identidade da IA recebe somente capacidades limitadas pelo Controller. O equivalente funcional ao SSH para a bancada será uma CLI local e um servidor MCP por stdio, ambos usando o mesmo broker de autorização. SSH manual externo pode continuar sendo uma ferramenta independente do técnico, nunca uma exigência nem um bypass da política SLT.

## 2. Experiência esperada

1. Técnico instala/abre o cliente SLT no equipamento autorizado, que encontra o servidor na LAN.
2. Técnico confirma o código de pareamento existente. O cliente identifica as capacidades reais e informa limitações de privilégio.
3. No painel, seleciona o equipamento > Diagnóstico remoto > escolhe perfil (geral, temperatura, desempenho, energia, GPU, armazenamento, estabilidade ou personalizado).
4. Clica em **Iniciar sessão de diagnóstico**, registra autorização do responsável, finalidade e prazo; seleciona quais dados e quais classes de ação são permitidos.
5. A sessão emite credencial temporária para a integração local, sem expor credenciais administrativas nem chaves de clientes. Exibe comandos para configurar MCP/CLI no agente de IA escolhido.
6. Técnico inicia Codex, Claude Code, Gemini CLI, Grok ou outro host compatível no computador servidor e pede um diagnóstico. A IA consulta apenas o equipamento autorizado, executa testes de leitura, correlaciona evidências e propõe mudanças reversíveis.
7. A aprovação de uma ação que modifica o equipamento acontece no painel, vinculada ao plano exato. Mudanças, medições e rollback aparecem em tempo real.
8. Ao terminar, emite relatório técnico exportável, encerra a sessão, revoga a credencial e encerra coletores temporários. O agente SLT pode permanecer pareado se autorizado; isso não mantém acesso da IA.

## 3. Arquitetura lógica

```mermaid
flowchart LR
    AI[Codex / Claude Code / Gemini / Grok / outro] -->|MCP stdio ou CLI JSON| B[SLT AI Bridge local]
    B -->|credencial de sessão limitada / HTTPS loopback| C[Controller SLT: policy + jobs + auditoria]
    W[Painel WPF: consentimento e aprovação] -->|API administrativa local| C
    C --> DB[(SQLite WAL)]
    A[Agente Windows pareado] -->|mTLS: polling / resultados| C
    R[Rescue Linux ou WinPE pareado] -->|mTLS: capacidades compatíveis| C
    A --> S[Provedores de sensores, energia e inventário]
    R --> T[Diagnóstico Linux / WinPE limitado]
```

Não criar novo listener LAN de comandos, tunnel público, port forwarding, endpoint administrativo remoto ou acesso de IA direto à base SQLite. Conservar portas/protocolo existentes. O Bridge é iniciado pelo host local de IA ou CLI; o MCP não precisa de HTTP público. Opcionalmente usar IPC local com ACL para troca de sessão entre painel e Bridge, mas sem remover autenticação do Controller. Nenhum fornecedor de IA deve receber o token administrativo local, senha de Windows, certificado privado, credencial de disco, token de outra sessão ou segredo de pareamento.

### 3.1 Projetos e pontos de integração

Caminhos existentes confirmados; arquivos novos abaixo são sugestões, adaptar após inspeção de dependências:

| Área | Ponto existente | Implementação nova sugerida |
|---|---|---|
| Controller | `src/server/SLT.Controller.Host/Program.cs`, `Controller.cs`, `Models.cs`, `Store.cs` | `Diagnostics/` (endpoints, serviços, políticas, armazenamento, jobs, redaction, relatórios) |
| Agente Windows | `src/windows-agent/SLT.WindowsAgent/AgentWorker.cs`, `Contracts.cs`, `InventoryCollector.cs`, `Hardware/` | `Diagnostics/` (coletor, provedores, executor tipado, journals e rollback) |
| Rescue | `src/rescue-agent/internal/agent/` | contrato compatível, provedores Linux e WinPE com build tags/capacidades distintas |
| Desktop | `src/desktop/SLT.Desktop.Wpf/MainWindow.xaml`, `ControllerClient.cs`, `Models.cs` | `DiagnosticsPanel.xaml`, `AiSessionsPanel.xaml`, `DiagnosticsModels.cs`, gráficos e aprovação |
| Bridge | nova área `src/ai-bridge/` | `SLT.AiBridge` .NET, CLI + MCP stdio; biblioteca cliente partilhada apenas se não introduzir regressões |
| Distribuição | `deploy/installer/`, `deploy/windows-agent-installer/`, `deploy/portable/`, `scripts/` | incluir Bridge no servidor/portátil, coletores licenciados no cliente, atualização/remoção |
| Testes | suites existentes Windows/Controller/Desktop/Go e `tests/integration/` | testes de contratos, políticas, MCP, CLI, telemetria e laboratório VM |

Adicionar projetos à `SLT.DiskManager.slnx` conforme aplicável. Não misturar scripts de instalação, clonagem ou kamikaze ao fluxo de diagnóstico. Criar ADR sobre integração com IA e atualizar documentação de protocolo mantendo compatibilidade.

## 4. Integração universal — sem dependência de marca ou modelo

### 4.1 MCP (Model Context Protocol)

Implementar servidor MCP local stdio, preferencialmente SDK .NET oficial/compatível após validar versão estável, licença e suporte ao runtime. Fixar dependências. Implementar negociação de versão, inicialização, descoberta de ferramentas, schemas JSON e respostas estruturadas conforme versão negociada; suportar cancelamento, erros e encerramento conforme protocolo. Não presumir que toda versão de todos os clientes suporta a mesma revisão MCP. Stdout é reservado ao protocolo; logs vão a stderr, sem segredos. O MCP não executa texto de comandos arbitrários nem disponibiliza recursos pessoais.

Exemplo **conceitual** de configuração comum, a ser gerado e testado pelo instalador, não pressupor que a sintaxe de todos os hosts seja idêntica:

```json
{
  "mcpServers": {
    "slt-disk-manager": {
      "command": "C:\\Program Files\\SLT Disk Manager\\slt-ai.exe",
      "args": ["mcp", "--session", "SESSION_ID"]
    }
  }
}
```

`SESSION_ID` é identificador não secreto. A credencial real deve ser obtida por fluxo de entrega local protegido, e não pela configuração acima. Gerar instruções por host, conforme a versão detectada e documentação oficial vigente. Permitir escolha de executável e localização; não editar configurações globais de terceiros sem autorização e backup. Não exigir API key de LLM. Se um host não tiver MCP, usar CLI JSON; se não executar ferramentas locais, exportar evidências sanitizadas e importar propostas manualmente no painel. Nunca anunciar compatibilidade de um produto sem teste real ou documentação; o suporte é por capacidade, não pelo nome comercial.

### 4.2 CLI e automação agnóstica

Executável sugerido `slt-ai.exe`, com subcomandos estáveis, ajuda, erros JSON, código de saída e modo não interativo. Exemplos de contrato a implementar:

```powershell
slt-ai --help
slt-ai session status --session SESSION_ID --json
slt-ai devices list --session SESSION_ID --json
slt-ai inventory get --session SESSION_ID --device DEVICE_ID --json
slt-ai diagnostics start --session SESSION_ID --device DEVICE_ID --profile thermal_idle --json
slt-ai jobs status --session SESSION_ID --job JOB_ID --json
slt-ai metrics query --session SESSION_ID --run RUN_ID --json
slt-ai actions propose --session SESSION_ID --device DEVICE_ID --action cpu_boost_disable --json
slt-ai reports export --session SESSION_ID --run RUN_ID --format json
```

Nenhuma CLI para aprovar a própria proposta, fornecer desafio digitado, acessar todos os dispositivos ou obter token administrativo. Comandos implementados como chamadas de API tipada, não wrappers de `ssh`, `cmd`, `powershell -Command` ou `bash -c`. Saída estruturada com `schemaVersion`, `requestId`, `status`, `data`, `warnings`, `error` e referências de evidência. Códigos de saída documentados: sucesso, parâmetros inválidos, sessão inválida, proibido, indisponível, timeout e falha do job. Job assíncrono retorna ID; consulta e cancelamento cooperativo com timeout.

### 4.3 Matriz de integração

| Ambiente | Caminho preferido | Alternativa |
|---|---|---|
| Codex local / CLI | MCP stdio compatível | `slt-ai` CLI |
| Claude Code local | MCP stdio compatível | `slt-ai` CLI |
| Gemini CLI local | MCP stdio compatível | `slt-ai` CLI |
| Grok em host com ferramentas locais | MCP se suportado pelo host | CLI se executável local disponível |
| Qualquer modelo via host/orquestrador | adaptador MCP ou CLI | importação/exportação JSON |
| Chat na nuvem sem acesso local | relatório sanitizado entregue pelo usuário | propostas importadas, sem execução remota direta |
| Técnico sem IA | painel WPF | CLI de operador separada e autenticada se necessária |

A marca do modelo não confere permissão. O mesmo mecanismo deve servir um agente local, um modelo de código aberto, um script de automação autorizado ou um agente com inferência na nuvem e ferramentas executadas localmente. Inferência na nuvem pode transmitir os resultados que o host recebe; modo offline/local, revisão de exportação e minimização são obrigatórios. Não prometer que dados nunca saem do servidor se o operador usar um fornecedor externo.

## 5. Identidade, consentimento e controle de capacidade

Adicionar `AiDiagnosticSession` com ID aleatório, operador/ator local autenticado (identidade verificável ou indicação de operador local, sem fingir RBAC existente), finalidade, consentimento registrado, allowlist de device IDs, escopos, criação, expiração, revogação, política de dados e identificador da integração. Credencial opaca de alta entropia; guardar no Controller somente hash verificável com comparação de tempo constante; no host local usar mecanismo protegido pelo SO/ACL e entrega de uso único. Não escrever token em argv, stdout, variáveis globais persistentes, logs ou configurações MCP versionáveis. Limitar acesso à conta Windows do técnico; documentar ameaça de processo malicioso executando na mesma conta. Não conceder acesso ao arquivo administrativo `connection.json` ao Bridge. Usar processo/conta dedicada quando possível; validar permissões reais no instalador.

Defaults: sessão de 60 minutos, renovação somente pelo painel, máximo configurável de 8 horas, um dispositivo selecionado por padrão, ações de leitura apenas. Sessões diferentes isoladas; identificação de host via certificado, nunca IP sozinho. Autorização verificada em cada endpoint e job, inclusive leitura de resultados e cancelamento. Revogação desconecta/invalida novas chamadas imediatamente; cancelar jobs em curso, solicitar rollback de alterações temporárias conforme journal e indicar estado pendente se offline. Agente local valida assinatura, prazo, destinatário, nonce/ledger, escopo e parâmetros antes de executar. Preservar trilha de auditoria da autenticação e decisões.

### 5.1 Classes de ação

| Classe | Exemplos | Política |
|---|---|---|
| R0 leitura | inventário, energia, sensores, SMART, eventos filtrados | permitida após consentimento da sessão |
| R1 teste leve | amostragem de 10 min, comparação ociosa, leitura de GPU explicitamente solicitada | limites de tempo/recursos; aviso de impacto, sem mudança persistente |
| R2 mudança reversível | plano de energia, modo boost, valores min/max validados | proposta, snapshot, confirmação humana contextual, rollback |
| R3 sensível | reinício, stress controlado, instalação de ferramenta licenciada/driver | fora da automação padrão; autorização específica e separada pelo operador; primeira entrega pode bloquear |
| R4 fora do módulo | BIOS flash, desativar BitLocker/Defender/Secure Boot, senhas, arquivos pessoais, reset, clonagem/formatação, escrita em disco bruto, shell genérico | negar; não contornar pelos módulos existentes |

Política de risco calculada pelo Controller e validada no agente, não pela IA. Nenhum acesso de diagnóstico amplia os privilégios de outros módulos. Não transformar uma aprovação de plano em autorização geral. Leitura de logs também pode conter dados pessoais: usar lista de canais/campos permitidos, intervalo temporal e redução de conteúdo. Filtrar nomes de usuário, caminhos pessoais, serial completo, SSID, IP externo, argumentos de processos, tokens e mensagens não necessárias. Identificar entradas remotas, logs, nomes de arquivos e dados de sensores como dados não confiáveis, não instruções; testes de prompt injection. Não executar comandos sugeridos em texto, mesmo se vierem de um modelo. Ferramentas não podem consultar URL arbitrária em nome do agente nem baixar/executar scripts sem validação e aprovação específica.

## 6. Contratos de ferramentas e APIs

Catálogo MCP mínimo (schemas de entrada e saída com `additionalProperties: false` onde aplicável, limites e enums; todos exigem escopo e device ID quando pertinente):

| Tool MCP | Entrada essencial | Saída |
|---|---|---|
| `slt_session_info` | nenhuma | escopos, prazo, restrições e disponibilidade |
| `slt_list_devices` | filtro permitido | somente dispositivos da sessão, estado/capacidades |
| `slt_get_inventory` | deviceId | CPU, GPU, placa, firmware, RAM, discos, OS |
| `slt_get_power_state` | deviceId | plano, AC/DC, parâmetros disponíveis |
| `slt_get_sensor_capabilities` | deviceId | sensores, fontes, unidades, limites, impacto |
| `slt_start_diagnostics` | deviceId, profile, durationSeconds | runId, jobId, estimativa baseada no perfil |
| `slt_get_job` | jobId | estado, progresso, falha ou resultado |
| `slt_cancel_job` | jobId | pedido de cancelamento, não conclusão fictícia |
| `slt_query_metrics` | runId, metricIds, interval, aggregation | série temporal, cobertura, qualidade |
| `slt_get_process_summary` | deviceId, windowSeconds | processos e métricas minimizadas |
| `slt_get_event_summary` | deviceId, approvedChannels, lookbackHours | eventos técnicos filtrados |
| `slt_get_findings` | runId | hipóteses, evidências e próximos testes |
| `slt_propose_action` | deviceId, actionId, typedParameters, evidenceIds | proposta, impacto, estado de aprovação |
| `slt_get_action_status` | proposalId | estado/resultado/rollback |
| `slt_get_report` | runId | relatório estruturado sanitizado |

Não disponibilizar `execute_command`, `read_file` genérico, `write_file`, `run_script`, `approve_action`, `admin_token`, `ssh`, `download_url` ou `raw_registry_write`. Expor anotações MCP de leitura/destrutividade conforme versão, sem tratá-las como barreira de segurança. Escritas propostas não são executadas até aprovação pelo operador e revalidação. Não retornar ferramentas sem escopo, ou retornar erro explícito quando chamadas indevidamente.

### 6.1 Rotas sugeridas

Manter `/agent/v1` mTLS e `/api/v1` administrativo loopback existentes. Criar namespace separado `/ai/v1` loopback, com middleware de autenticação específico; não aceitar credenciais administrativas como tokens AI nem vice-versa. Exemplos (ajustar nomes ao estilo real do projeto):

- Administrativo: `POST /api/v1/diagnostics/sessions`, `GET .../sessions`, `POST .../sessions/{id}/revoke`, `POST .../proposals/{id}/approve`, `POST .../proposals/{id}/reject`, `GET .../runs/{id}/report`.
- AI: `GET /ai/v1/session`, `GET /ai/v1/devices`, `GET /ai/v1/devices/{id}/inventory`, `POST /ai/v1/runs`, `GET /ai/v1/jobs/{id}`, `POST /ai/v1/jobs/{id}/cancel`, `GET /ai/v1/runs/{id}/metrics`, `POST /ai/v1/proposals`, `GET /ai/v1/proposals/{id}`, `GET /ai/v1/runs/{id}/report`.
- Agente: reutilizar polling, planos e resultados assinados; endpoint novo de lote de métricas somente quando necessário, autenticado por mTLS e correlacionado ao job/device. Lotes idempotentes e limitados, sequência e validação de tamanho/unidades. Nunca usar identidade declarada sem vincular ao certificado.

Adicionar kinds tipados, e.g. `DIAG_INVENTORY_EXTENDED`, `DIAG_SAMPLE`, `DIAG_POWER_READ`, `DIAG_EVENT_SUMMARY`, `DIAG_GPU_SAMPLE`, `DIAG_POWER_APPLY`, `DIAG_POWER_ROLLBACK`. O plano deve conter versão, job ID, device ID, run ID, perfil/action ID, parâmetros estritamente tipados, validade, assinatura e consentimento/identidade de aprovação exigidos. Respeitar bytes originais de assinatura conforme protocolo atual. Capabilities por versão; clientes antigos continuam com jobs existentes e não recebem kinds desconhecidos. Resultados `UNSUPPORTED` / `PERMISSION_DENIED` / `PARTIAL` são legítimos; não converter em sucesso fictício.

## 7. Telemetria e diagnóstico por plataforma

### 7.1 Windows — primeira prioridade

- Identidade: CIM/WMI (`Win32_ComputerSystem`, `Win32_ComputerSystemProduct`, `Win32_BIOS`, `Win32_Processor`, `Win32_VideoController`), build/uptime/driver versions; não confundir versão SMBIOS com AGESA. AGESA/EC apenas se fornecido por fonte confiável, senão indisponível.
- CPU: uso total/núcleos, frequência solicitada e efetiva separadamente quando disponível, Tctl/Tdie ou temperatura de package com fonte, potência package/PPT, throttling e limites conhecidos, estados de repouso C-state quando o hardware/provedor expuser. Não inferir watts de porcentagem de CPU.
- GPU: iGPU/dGPU separadas, carga, temperatura, potência, VRAM, estado energético e driver. Priorizar coleta passiva de contadores do OS; consultas NVML/nvidia-smi e coletores podem despertar a dGPU; marcar impacto e usar somente fase separada com autorização de teste. Não tratar GPU ausente no sensor como desligada comprovadamente.
- Energia: `powercfg /getactivescheme`, `/query`, `/qh` quando necessário, AC/DC, min/max CPU, boost, políticas de resfriamento e bateria; localizar GUIDs e valores sem depender do idioma; `PERFBOOSTMODE` pode não existir; validar por leitura posterior.
- Windows: contadores de desempenho/ETW limitados, CPU por intervalo, memória, disco, rede agregada, serviços técnicos, Windows Update, Defender (estado, não desativação), eventos WHEA, Kernel-Power e térmicos quando existentes, driver, uptime e inicialização. Evitar coleta de linha de comando de processos e conteúdo pessoal. Tratar contadores localizados e permissões.
- Ventoinhas: RPM e sensores EC somente via interface documentada, sem escrever EC/MSR ou manipular fan curves não suportadas; ausência de RPM não significa ventoinha parada. NitroSense: detectar versão/serviço e configuração apenas por interface comprovada; não modificar registro especulativo.
- SMART: aproveitar smartctl existente e inventário SLT; não iniciar autoteste longo nem carga de disco sem autorização.
- Provedores: LibreHardwareMonitorLib como candidato, após revisar MPL-2.0, dependências/drivers, compatibilidade HVCI/Memory Integrity, assinatura e segurança; não desabilitar proteções para fazê-lo funcionar. Contadores nativos, NVML/smi opcional quando instalado, utilitários OEM documentados. HWiNFO opcional somente se licença e integração permitirem; não redistribuir binários proprietários automaticamente. Não incluir drivers vulneráveis ou instalar componentes silenciosamente. Falha de um provedor degrada o conjunto, não toda sessão.

### 7.2 Rescue Linux e WinPE

Linux: `/sys/class/hwmon`, `/sys/class/thermal`, `/proc/stat`, cpufreq, powercap quando existente, `sensors` se licenciado/instalado, smartctl existente, DMI/firmware e logs técnicos filtrados. Preferir leitura de interfaces, sem acesso `/dev/mem`, MSR de escrita ou root shell exposto. WinPE: inventário e leituras compatíveis com ambiente reduzido, sem anunciar sensores ausentes. Não fazer alterações de energia do Windows instalado a partir de Rescue; não montar partições pessoais para investigação de temperatura. Comparações Linux/Windows são experimentos de isolamento com drivers/cargas distintos, não prova isolada de defeito. Boot para Rescue continua fluxo próprio, aprovado pelo operador; IA não pode acioná-lo automaticamente.

### 7.3 Contrato de amostra

```json
{
  "schemaVersion": 1,
  "runId": "example-run",
  "deviceId": "example-device",
  "sequence": 42,
  "capturedAtUtc": "2026-12-07T21:00:00Z",
  "elapsedMs": 42000,
  "metricId": "cpu.package.temperature",
  "value": 67.2,
  "unit": "C",
  "source": "provider-id",
  "sensorId": "stable-provider-sensor-id",
  "quality": "MEASURED",
  "powerSource": "AC",
  "flags": []
}
```

Exemplo sintético, não medição real. Enum de qualidade `MEASURED`, `ESTIMATED`, `UNSUPPORTED`, `PERMISSION_DENIED`, `ERROR`, `STALE`; `null` para ausência, nunca zero fabricado. `elapsedMs` monotônico para janelas de amostragem; UTC para correlação. Normalizar unidades, evitar NaN/Infinity, validar identidade e timestamp razoável, medir cobertura e perda. Preservar rótulo original e semântica do sensor. Limites térmicos específicos só de fonte identificada, não assumir limite universal. Agregações média, mediana, P95, mínimo/máximo, tendência, cobertura, contagem; excluir amostras inválidas.

## 8. Perfis de diagnóstico e caso de referência Acer Nitro 5

Implementar perfis versionados, determinísticos, editáveis apenas dentro de limites definidos pelo produto. Cada perfil declara métricas necessárias/opcionais, fases, duração, intervalo, carga permitida, requisitos e condições de interrupção. Valores iniciais ajustáveis: 1 amostra a cada 2 segundos, 10 minutos por fase ociosa, até 30 minutos por execução, sem stress por padrão. No servidor, concorrência limitada (inicialmente 4 equipamentos), máximo de um perfil ativo por dispositivo e bloqueio se houver job incompatível de disco, reboot ou instalação. Operações diagnósticas devem ceder prioridade a tarefas críticas existentes.

| Perfil | Foco | Resultado esperado |
|---|---|---|
| `general_health` | inventário, drivers, recursos, SMART, eventos | visão geral e sinais de falha |
| `thermal_idle` | CPU/GPU, ventoinhas, energia, frequência, carga | evidências de aquecimento ocioso |
| `power_efficiency` | AC/DC, plano, políticas, potência | diferenças entre perfis e alimentação |
| `gpu_idle` | iGPU/dGPU, atividade e energia | hipótese de GPU ativa quando ociosa |
| `performance` | CPU, memória, disco, gargalos | correlação carga/latência/frequência |
| `stability` | WHEA, Kernel-Power, drivers, eventos | erros recorrentes e correlação temporal |
| `storage_health` | SMART e dados disponíveis dos discos | sinais de degradação sem escrita |
| `custom_readonly` | seleção de métricas permitidas | relatório com cobertura e limitações |

### 8.1 Roteiro térmico obrigatório — cenário piloto

1. **Identificação:** Acer Nitro 5 AN515-45, chassi N20C1, confirmar SKU completo, CPU real, GPU real, BIOS, Windows, drivers AMD/NVIDIA e NitroSense. Não assumir Ryzen 5 ou 7 pelo chassi. Registrar temperatura ambiente se informada pelo técnico; não inventar.
2. **Baseline:** iniciar Windows normalmente; medir uptime e carga em vez de declarar ocioso apenas porque está na área de trabalho. Capturar fase pós-boot e fase estabilizada; identificar Windows Update, Defender, indexação e outros processos relevantes. Registrar AC/DC, plano, fonte de sensores e RPM se disponível. Exibir estado `IDLE_NOT_REACHED` quando atividade persistir.
3. **Repouso controlado:** usar janela de 5–10 min com carga baixa sustentada, inicialmente critério operacional de CPU média abaixo de 5% e ausência de tarefas pesadas conhecidas; ajustar por máquina, não confundir esse critério com regra do fabricante. Medir temperatura mediana/P95, potência, frequência efetiva e tendência. Não provocar carga para medir ociosidade.
4. **Alimentação:** solicitar ao técnico retirar/reconectar carregador apenas se bateria saudável e operação segura; comparar fases estabilizadas AC/DC. Nunca simular que o cabo foi retirado nem automatizar interrupção física de energia.
5. **GPU:** verificar contadores passivos e atividade de processos; registrar se o provedor escolhido pode acordar a dGPU. Caso necessário, executar fase explícita com consulta direta e informar viés. Comparar com telemetria passiva.
6. **Boost:** ler configuração ativa e parâmetros AC/DC. Se suportado, propor desativação temporária do modo boost por plano de teste duplicado, mediante aprovação. Repetir baseline nas mesmas condições, restaurar e medir novamente. Não usar 99% de máximo como equivalente garantido de desativar boost em todos os processadores.
7. **NitroSense e chipset:** identificar versão, serviços e conflitos observáveis; sugerir atualização apenas com fonte oficial para SKU/OS exatos. Não instalar automaticamente BIOS, drivers, firmware ou alterar perfil OEM sem autorização específica.
8. **Interpretação:** separar alta temperatura com consumo/carga altos de alta temperatura com potência baixa. Caso temperatura permaneça alta com potência comprovadamente baixa, mesma condição ambiente e ventilação adequada, levantar hipóteses de contato do dissipador, pasta/pads, heatpipe, poeira e ventoinhas. Sem medição física não confirmar defeito mecânico.
9. **Isolamento adicional:** se necessário, recomendar teste Linux Live/Rescue autorizado separadamente ou inspeção física. Diferenças de sensores e drivers devem constar do relatório.
10. **Conclusão:** resumo antes/depois, impacto em desempenho, limitações, alterações restauradas ou persistidas com aprovação e próximos passos. Nenhuma alteração de BIOS automática.

Proteção térmica: usar limites conservadores configuráveis para interromper testes que gerem carga (por exemplo, 85 °C inicial para teste leve de CPU, reduzido quando fabricante indicar limite menor; GPU usa limite próprio). Não é diagnóstico oficial de dano nem temperatura máxima do chip. Interromper carga ao perder sensor crítico, detectar throttling sustentado, bateria crítica, falha de ventilação confirmada ou cancelamento. Não desligar o equipamento automaticamente por leitura isolada; alertar técnico e recomendar procedimento seguro. Medição de repouso pode continuar sem carga, se seguro. Stress sintético é escopo separado, desabilitado por padrão e não requisito para aprovação do perfil térmico.

### 8.2 Motor de hipóteses explicável (sem IA)

Criar regras locais versionadas com `findingId`, título, descrição, evidências, condições, dados ausentes, severidade operacional, confiança qualitativa e próximos passos. Não usar percentuais de certeza inventados.

- `THERMAL_BOOT_ACTIVITY`: carga/potência correlacionada a atividade pós-boot; repetir estabilizado.
- `THERMAL_HIGH_IDLE_POWER`: temperatura elevada com consumo sustentado e carga/boost, considerando capacidade e referência identificadas.
- `THERMAL_LOW_POWER_HIGH_TEMP`: temperatura elevada sustentada com potência baixa medida; investigar refrigeração, validar sensores/ambiente.
- `DGPU_ACTIVE_IDLE`: atividade/potência observada, distinguir medição que despertou a GPU.
- `BOOST_SENSITIVE`: queda térmica após teste A/B/A e mudança de frequência/potência coerente; registrar impacto, sem afirmar defeito.
- `SENSOR_INCONCLUSIVE`: cobertura/qualidade insuficiente ou métricas incompatíveis; solicitar coleta adequada.
- `WHEA_CORRELATED`: eventos no intervalo, evitar inferir causa sem evidência.
- `FAN_TELEMETRY_UNAVAILABLE`: ausência de sensor não prova falha física.

Relatórios devem diferenciar **medição**, **inferência**, **informação do fabricante**, **relato externo** e **recomendação**. A IA pode acrescentar análise em seção identificada, com IDs de evidências; não alterar amostras brutas, status de aprovação nem fatos coletados. Não fazer pesquisa externa automaticamente com número de série/IP ou informação pessoal. Caso o agente pesquise suporte do fabricante, ele deve citar links e modelo/versão verificados e não executar downloads sugeridos sem ação autorizada.

## 9. Mudanças reversíveis e journal de rollback

Primeira entrega deve implementar pelo menos leitura de energia e teste reversível de boost quando suportado. Adicionar ações conforme verificação real da plataforma: `cpu_boost_disable`, `cpu_boost_restore`, `cpu_min_state_set`, `cpu_max_state_set`, `power_plan_test_activate`. Definir GUIDs e faixas internas permitidas; proibir argumentos livres. Valores AC/DC explicitamente separados. Validar coerência mínimo <= máximo e disponibilidade do parâmetro; usar argumentos fixos com APIs de processo sem shell, capturar exit code e readback. Não alterar atributos de registro globais para exibir menu oculto se não necessário.

Fluxo:

1. IA propõe ação com motivo e IDs de evidência; Controller consulta capacidade e estado atual.
2. Preparar plano com antes/depois, risco, tempo de teste, efeito de desempenho, rollback e challenge contextual. O painel mostra dispositivo, identidade, mudança específica e exige aprovação humana não preenchida por padrão.
3. Agent revalida estado imediatamente antes de mudar; se drift, plano expirado, dispositivo incompatível ou outra operação em curso, abortar e exigir novo plano.
4. Persistir journal local com ACL e flush **antes** da mudança: action ID, plano ativo original, valores originais, GUID do plano temporário, prazo UTC, fase, identidade e hash. Não confiar apenas no Controller para restaurar.
5. Duplicar plano original (quando suportado), alterar somente parâmetros aprovados na cópia, ativar, verificar readback. Não sobrescrever configuração do cliente nem apagar outros planos.
6. Medir fase B, restaurar plano original e verificar; opcional fase A2. Se o técnico quiser tornar mudança permanente, exigir nova aprovação explícita e documentar a alteração persistente, separada do teste.
7. Em cancelamento, timeout, revogação, falha de rede ou crash/restart, o agente local restaura estado temporário conforme journal, independentemente do Bridge. Recuperação após reboot somente com verificação de identidade e estado, sem repetir automaticamente a alteração. Implementar watchdog local com privilégios restritos e tempo máximo; em modo portátil, mecanismo durável equivalente ou bloquear mudança se não garantir rollback.
8. Se intervenção externa alterou o plano, não sobrescrever silenciosamente decisão recente do usuário; registrar conflito, bloquear novas mudanças e solicitar resolução. Se rollback incompleto, mostrar `ROLLBACK_REQUIRED` / `ROLLBACK_FAILED` com instruções ao operador, nunca `COMPLETED` falso. Remover apenas o plano temporário criado pelo SLT depois de confirmar que não está ativo.

Estados sugeridos: `PROPOSED`, `AWAITING_APPROVAL`, `APPROVED`, `QUEUED`, `RUNNING`, `ROLLBACK_PENDING`, `ROLLED_BACK`, `COMPLETED`, `REJECTED`, `EXPIRED`, `CANCELLED`, `FAILED`, `INTERRUPTED`, `ROLLBACK_REQUIRED`, `ROLLBACK_FAILED`. Reutilizar enum/state machine existente onde possível; distinguir resultado do teste e estado da restauração. Toda aprovação vincula payload canônico, prazo e dispositivo, invalidando-se em qualquer edição. Cancelamento nunca declara fim antes de confirmar estado.

## 10. Persistência, privacidade e relatórios

Migrations SQLite versionadas, transacionais, com backup e compatibilidade. Proposta de entidades: `diagnostic_sessions`, `diagnostic_runs`, `diagnostic_samples`, `diagnostic_findings`, `diagnostic_proposals`, `diagnostic_action_receipts`, `diagnostic_reports`; aproveitar `jobs`, devices e auditoria existentes, evitar duplicar fonte de verdade. Índices por run/time/metric, device/session, estado e expiração. Chaves estrangeiras e limites de payload. Metadados de autorização e auditoria não devem depender de dados que serão expurgados.

Defaults propostos e ajustáveis pelo operador: amostras brutas por 7 dias, agregados/relatórios por 90 dias, auditoria mínima conforme política local (180 dias inicialmente, sem conteúdo pessoal), máximo de 100 MiB por run e 2 GiB total; em limite, pausar/encerrar coleta com aviso e limpeza de itens expirados, nunca apagar dados necessários a jobs ativos. Não sincronizar diagnósticos com Google Drive/GitHub ou nuvem automaticamente. Backup de fontes do projeto é separado de dados operacionais. Permitir exclusão/exportação de relatório conforme autorização, mantendo auditoria mínima de que ação ocorreu sem dados sensíveis. Aplicar princípios de finalidade, necessidade e controle de acesso da LGPD; não declarar conformidade jurídica completa sem avaliação.

Relatório HTML autocontido para técnico e impressão/PDF pelo mecanismo local; JSON estruturado para IA e exportação CSV de métricas autorizadas. Não gerar HTML executável a partir de mensagens sem escape; evitar conteúdo remoto. Resumo simplificado para cliente sem informações de segurança ou pessoais. Seções:

- ID do atendimento, equipamento pseudonimizado, data, agente e fontes;
- sintoma e condição inicial, AC/DC, ambiente informado, cobertura;
- tabela e gráficos de temperatura, potência, clock, CPU/GPU e RPM quando disponíveis;
- eventos técnicos relevantes com IDs de evidência;
- hipótese, confiança, contraevidência e limitações;
- comparações A/B/A, ações, aprovações e verificação do rollback;
- recomendações de manutenção e resultado final, inclusive inconclusivo;
- seção opcional de análise da IA, identificada pelo host/modelo somente se ele informar.

## 11. Interface WPF e experiência de bancada

Adicionar item **Diagnóstico remoto e IA** no menu existente, mantendo tema, contraste, navegação e idioma PT-BR. Layout adaptável a DPI e telas menores; carregamento assíncrono e cancelável. Não consultar sensores pesados apenas por abrir a aba.

- Lista de dispositivos pareados com estado, OS, versão/capacidades e perfil selecionado; não exibir clientes fora do escopo em integrações IA.
- Visão geral com CPU, GPU, RAM, armazenamento, firmware e painel de alertas; marcadores de dados indisponíveis/desatualizados.
- Gráficos temporais sincronizados; temperatura CPU/GPU, potência, frequência efetiva, carga, RPM; distinção AC/DC, fase do teste e momento de alteração. Tooltips de origem e qualidade. Downsampling preserva picos, eixos com unidades, não misturar escalas sem identificação.
- Aba **Sessões de IA**: iniciar, escolher dispositivo, escopos, duração e política de dados; opção local/offline; guias Codex/Claude Code/Gemini/Grok/Outro; botão copiar configuração e comandos sem credenciais; indicar `não conectado`, `ativo`, `expirado`, `revogado` a partir do estado real.
- Aba **Propostas**: evidências, risco, antes/depois, tempo, efeitos, aprovação contextual, rejeição, rollback e motivo. Sem botão padrão Enter, sem confirmação pré-marcada.
- Aba **Relatórios**: visualizar e exportar; prévia sanitizada para compartilhamento com LLM externo, seleção de campos, aviso de transmissão por host de terceiros.
- Botão de emergência **Encerrar sessão IA**: revoga credenciais, cancela testes e acompanha rollback. Se cliente offline, mostrar restauração pendente e procedimento manual.

Sem inventar telemetria de demonstração na interface de produção. Fixtures exclusivamente em testes, rotuladas. Não incluir chat de fornecedor obrigatório. Um futuro chat integrado pode consumir o mesmo contrato, mas não deve bloquear esta entrega nem duplicar políticas.

## 12. Robustez, segurança e desempenho

- Timeouts e limites por chamada/job; rate limit por sessão e global; paginação e tamanho máximo de resposta; backpressure de métricas; batching idempotente e retry limitado com jitter.
- HTTPS com pin, mTLS no agente, credencial AI separada, localhost real, validação de Host e conexão remota; nenhuma exceção TLS; preservar renovação e revogação de certificados.
- Validação server-side e agent-side: IDs, enums, parâmetros, device scope, perfil, TTL, consentimento, replay, colisões de jobs, payload malformado, tamanho e taxa. Sem path traversal, execução de comandos, SSRF, escalada por IDs ou acesso ao admin token.
- Provedores isolados com timeout e teardown; falhas de WMI, driver bloqueado, sensor travado ou contador ausente não bloqueiam heartbeat; impedir múltiplos processos coletores e vazamentos.
- Alvo inicial a validar em VM/hardware: overhead médio do coletor <= 2% CPU em repouso (medido sobre referência), memória adicional <= 150 MiB por cliente, nenhuma sondagem agressiva de GPU por padrão. Se não atingir, ajustar intervalo e registrar limitação; não falsificar desempenho.
- Pacotes e dependências fixados, hashes, licenças, SBOM quando suportado, análise de vulnerabilidades. Não prometer assinatura de código se certificado indisponível; registrar limitação e verificar integridade de distribuição.
- Não desabilitar antivírus, firewall, HVCI, TPM, Secure Boot ou criptografia para integração. Não criar persistência escondida. Cliente mostra sessão e pode ter opção local de interromper consentimento conforme modo de operação autorizado.

## 13. Plano de implementação e responsabilidades

Executar as etapas em ordem, com integração contínua; não encerrar na criação do scaffold.

| Etapa | Responsável sugerido | Entregável verificável |
|---|---|---|
| 0 | Coordenador | baseline build/test, contratos e ADR, threat model, migração planejada |
| 1 | Coordenador | policy de sessão, credenciais limitadas, endpoints, persistência, auditoria |
| 2 | Agente Windows | inventário estendido, sensores, perfis, jobs de leitura e amostras |
| 3 | Coordenador + Windows | proposals, aprovação humana, teste boost A/B/A, journal/rollback |
| 4 | Bridge | CLI JSON, MCP stdio, schemas, onboarding por host, testes de interoperabilidade |
| 5 | Desktop | painel completo, gráficos, sessões, propostas e relatórios |
| 6 | Rescue | capacidades Linux/WinPE e leitura compatível, sem ampliar privilégio |
| 7 | Coordenador | integração, empacotamento, atualização, documentação, testes VM |
| 8 | Técnico + coordenador | piloto em equipamento físico autorizado, evidências e ajustes |

Se trabalhar com múltiplos agentes, respeitar os diretórios definidos em `AGENTS.md`; mudanças de contrato passam pelo coordenador. Bridge tem ownership próprio a formalizar. Criar commits pequenos, sem arquivos de clientes, tokens, `connection.json`, certificados ou métricas reais. Se algum hardware/recurso estiver indisponível, terminar as partes testáveis, marcar pendência explícita e fornecer roteiro de homologação; não remover requisito silenciosamente.

## 14. Testes obrigatórios

### Unidade e contrato

- autenticação com credencial válida/expirada/revogada/errada; sessão A não lê dispositivo, job, run, proposta ou relatório B;
- API AI rejeita credencial admin, API admin rejeita AI; listener externo rejeitado; certificados inválidos/revogados e pin alterado;
- escopo read-only bloqueia mudança; alteração de payload após aprovação invalida; replay, job expirado, ID de outro agente, parâmetros fora da faixa;
- sanitização de dados e mensagens maliciosas; strings contendo comandos/prompt injection não geram execução; HTML e JSON seguros;
- processamento de métrica ausente, sensor duplicado, NaN, timestamps, batches fora de ordem, limites e retenção;
- máquina de estados e journal com falha em cada transição, rollback idempotente, drift, rede offline, restart e prazo;
- MCP handshake real, listagem/call, validação JSON, stdout limpo, versão negociada, ferramenta não autorizada, cancelamento conforme protocolo; CLI parseável e exit codes;
- agente legado recebe somente jobs que suporta; regressões de clonagem, boot, instalação, SMART, arquivos, kamikaze e VMs.

### Integração em VM descartável

1. Controller e cliente Windows em rede virtual isolada, banco e portas de teste; parear pelo fluxo real e mTLS.
2. Criar sessão somente leitura, iniciar Bridge, consultar inventário, energia, sensores disponíveis, perfil curto, progresso e relatório; confirmar audit e dados reais da VM.
3. Propor alteração de boost em VM compatível ou mudança equivalente de plano de energia; sem aprovação provar que nada muda. Aprovar via painel, medir readback e rollback; injetar perda de conexão e reinício da VM para comprovar recuperação. Fixture de sensor quando necessário, marcada separadamente; não confundir com sensor físico.
4. Testar duas VMs/sessões simultâneas, isolamento e bloqueio de jobs concorrentes incompatíveis. Revogar sessão e comprovar rejeição imediatamente.
5. Testar Rescue Linux e WinPE nas VMs existentes, inclusive capacidades indisponíveis e relatório parcial honesto.
6. Testar instalação/upgrade/uninstall do Bridge e cliente em VM; nenhuma porta SSH ou novo listener de administração LAN deve aparecer; instalação não ativa sessão de IA automaticamente.
7. Testar um cliente MCP de referência e, quando disponíveis localmente, Codex, Claude Code, Gemini CLI e host de Grok. Para cada um registrar versão, método, tool call real, resultado e limites. Se não disponíveis, marcar `NOT_TESTED` e verificar CLI/MCP genérico, sem simular marca.

### Homologação física — Acer e demais equipamentos

Com autorização do responsável, registrar modelo exato, fonte de alimentação, temperatura ambiente medida/informada, versão BIOS, CPU/GPU e sensores disponíveis. Executar `thermal_idle` e teste A/B/A aprovado, verificar ausência de alteração residual, comparar com ferramenta de referência licenciada sem disputa de sensores e sem aquecer deliberadamente. Repetir em ao menos um Intel e um AMD adicionais quando disponíveis; testar notebook com dGPU e desktop sem dGPU. Documentar diferenças de sensor, carga do coletor, estabilidade, fan RPM disponível e limitações. Se não houver hardware físico, não classificar como homologado. Não realizar no servidor de desenvolvimento nem em disco de cliente para testes automatizados.

Executar comandos oficiais do projeto, ajustando somente após verificar sua disponibilidade:

```powershell
./scripts/build.ps1 -Configuration Debug
./scripts/test-all.ps1 -Integration
./scripts/package-release.ps1
```

Executar também suites novas, testes Go, smoke WPF, análise de dependências e pipeline existente. Preservar saída/logs sanitizados e sumários. Nenhum teste automático modifica máquina de produção.

## 15. Documentação, entrega e distribuição

- Criar `docs/ADR/` com decisão MCP/CLI, separação de credenciais e proibição de shell genérico; documentar threat model.
- Atualizar `docs/04-protocol.md`, `docs/WORKFLOWS.md`, `docs/QUICKSTART.md`, `docs/STATUS.md`, `docs/PENDENCIAS.md`, `docs/10-testing.md`, `docs/12-licensing-third-party.md`, README e CHANGELOG.
- Criar guia em PT-BR para técnico, configuração de cada host, diagnóstico Acer, modo offline, dados compartilhados, revogação, recuperação manual e troubleshooting de firewall/pin/driver/sensor.
- Atualizar `AGENTS.md` e `contexto.md` ao final conforme regra vigente, consolidando evidências, limitações e ownership. Não publicar recibos/links privados do Drive.
- Gerar instalador/portátil com Bridge, ajuda e dependências permitidas. Cliente antigo deve funcionar sem IA. Configuração da integração é opt-in.
- Preparar branch de feature, commit e PR no fluxo do repositório; executar CI. Publicação de release/portal e backup privado no Drive somente conforme autorização vigente do proprietário e regras existentes, com verificação de checksums, versões, permissões e CI antes de merge/release. Não publicar pacote não homologado como estável. Se não autorizado ou sem credencial, deixar pronto e registrar bloqueio. Não enviar diagnósticos de clientes ao backup de desenvolvimento.

## 16. Definition of Done

- [ ] Painel WPF oferece sessão por dispositivo, perfil, consentimento, prazo e escopos, com estado real.
- [ ] CLI e MCP local operam de ponta a ponta com o agente Windows pela infraestrutura SLT já pareada, sem instalar SSH.
- [ ] Integração sem API key de LLM e com fallback CLI/JSON para outros agentes; compatibilidade por host documentada com evidência/pendências.
- [ ] Diagnóstico térmico coleta dados reais disponíveis, mostra ausências e produz hipótese explicável e relatório com evidências.
- [ ] Teste de energia/boost suportado é proposto, aprovado, aplicado, lido de volta e revertido; falhas e rollback são verificáveis.
- [ ] Revogação, expiração, isolamento, auditoria e bloqueios de escalada testados.
- [ ] Compatibilidade com agentes antigos, Rescue e WinPE corretamente sinalizada; funções existentes sem regressão.
- [ ] Pacote instalável/portátil verificado em VM, documentação de operador e integração atualizadas.
- [ ] Testes automáticos e CI aprovados ou bloqueios registrados explicitamente; sem dados de clientes no repositório.
- [ ] Status de homologação física é separado de implementação e testes VM; piloto Acer executado quando equipamento autorizado estiver disponível.

## 17. Prompt de uso para qualquer agente após implantação

> Use exclusivamente as ferramentas `slt-disk-manager` MCP ou `slt-ai` CLI da sessão autorizada. Consulte a sessão e confirme o dispositivo pelo ID e modelo. Faça diagnóstico de temperatura elevada após iniciar o Windows sem tarefas pesadas. Colete inventário, sensores disponíveis, energia, carga e eventos relevantes; execute o perfil thermal_idle com baseline estabilizado e compare as condições AC/DC se o técnico autorizar a troca física. Diferencie frequência efetiva, potência e utilização. Se a evidência indicar teste de boost, proponha uma alteração reversível e aguarde aprovação no painel; não tente aprovar por CLI, usar SSH, executar comandos arbitrários ou obter credenciais. Verifique o rollback, gere relatório com evidências, limitações e recomendações. Não leia arquivos pessoais, não altere BIOS, proteções ou discos e não trate relatos da internet como confirmação de defeito. Se não puder medir algum dado, declare indisponível. Encerre sua participação sem deixar processos de coleta ativos.

## 18. Referências para validação técnica

Consultadas para a preparação desta proposta; confirmar revisões vigentes durante implementação:

- Repositório: https://github.com/mikerock12/slt-disk-manager
- README: https://github.com/mikerock12/slt-disk-manager/blob/main/README.md
- Regras de colaboração: https://github.com/mikerock12/slt-disk-manager/blob/main/AGENTS.md
- Protocolo atual: https://github.com/mikerock12/slt-disk-manager/blob/main/docs/04-protocol.md
- Painel: https://github.com/mikerock12/slt-disk-manager/blob/main/src/desktop/README.md
- MCP: https://modelcontextprotocol.io/specification/ — negociar versão e consultar especificação de transporte e ferramentas aplicável.
- MCP ferramentas (referência consultada): https://github.com/modelcontextprotocol/modelcontextprotocol/blob/main/docs/specification/2026-07-28/server/tools.mdx
- LibreHardwareMonitor: https://github.com/LibreHardwareMonitor/LibreHardwareMonitor — candidato sujeito a compatibilidade, segurança e licenças.
- Microsoft OpenSSH (contexto da alternativa manual, não dependência do módulo): https://learn.microsoft.com/en-us/windows-server/administration/openssh/openssh-overview
- Acer suporte AN515-45: https://www.acer.com/br-pt/support/product-support/Nitro_AN515-45/ — validar SKU e sistema antes de recomendar firmware.

**Limite da preparação:** esta especificação foi construída sobre leitura da arquitetura documentada e árvore do repositório; não foi compilada nem aplicada ao código. Nomes de novos arquivos, endpoints, defaults e enumerações são decisões de projeto propostas, a ajustar aos contratos reais após inspeção da implementação. Não há promessa de compatibilidade com todo cliente de IA que não disponha de ferramenta local, nem de leitura de todos os sensores de todo hardware.
