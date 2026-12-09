# Entrega — 0.1.0-beta.9

Data: 2026-12-08 • Estágio: beta de laboratório, sem homologação física.

## Funcionalidades

- Painel **Diagnóstico remoto e IA**: oito perfis, execução nativa sem IA, dispositivos e
  capacidades, telemetria com fonte/qualidade/unidade, gráficos com picos/lacunas, findings,
  sessões temporárias, propostas, relatórios e exclusão auditada.
- `slt-ai`: MCP stdio (JSON-RPC, três revisões negociadas) e CLI JSON com 15 ferramentas,
  envelopes, cancelamento, timeout e códigos de saída. Sem shell, aprovação por IA, arquivos
  genéricos, download de URL ou credenciais administrativas.
- Controller: `/ai/v1` loopback+Host local+Bearer AI separado; sessões com hash, consentimento,
  finalidade, prazo, escopos e allowlist; jobs assinados `DIAG_*`, lotes mTLS idempotentes,
  persistência SQLite v3, quotas, retenção, auditoria e relatórios sanitizados.
- Windows: CIM/WMI, firmware, drivers e serviços técnicos; PDH; AC/DC e energia por GUID;
  processos/eventos minimizados; SMART/NVMe por smartctl; sensores ausentes explícitos.
- Rescue Linux: hwmon/thermal/proc/stat/cpufreq/powercap/DMI/SMART. WinPE anuncia somente
  capacidades compatíveis. Agentes antigos não recebem jobs desconhecidos.
- Energia reversível: proposta com evidências, aprovação humana por payload/challenge, revalidação,
  journal privado com flush, plano duplicado, readback, agregações A/B/A quando há coletor,
  cancelamento/watchdog, recuperação de restart, drift/conflito e rollback idempotente.
- Pacote portátil/instalador do servidor incluem Bridge autocontido; cliente não o inclui.
  Instalação não cria sessão AI nem abre SSH/listener administrativo novo.

## Decisões

- Reutilização do polling HTTPS, pin, mTLS e planos RSA; `/ai/v1` não aceita token administrativo.
- Credencial devolvida uma vez ao painel, DPAPI CurrentUser/ACL no host e somente hash no Controller.
- MCP implementado com BCL, sem dependência de SDK/fornecedor; stdout somente protocolo.
- Nenhum driver de kernel de sensores de terceiros é instalado silenciosamente. Ausência de dados
  permanece ausência. BIOS/firmware/segurança/discos pessoais e shell irrestrito são proibidos.
- Detalhes: ADR006, `docs/07-diagnostics-ai-contract.md`, `docs/03-security-threat-model.md`.

## Verificações executadas

Build Debug e `scripts/test-all.ps1 -Integration` com PowerShell 7: **exit 0**.

| Suíte | Resultado | Escopo |
|---|---:|---|
| Controller | 331/331 | Inclui 54 verificações de diagnóstico/sessão/segurança |
| Windows Agent | 90/90 | Contratos, coletores falsos, SMART, energia, A/B/A e rollback |
| AI Bridge | 90/90 | CLI/MCP real, TLS, protocolo, cancelamento e códigos |
| Desktop | 100/100 | XAML, DPAPI/ACL, defaults, gráficos, propostas e relatórios |
| Network Boot | 113/113 | Regressão sintética/loopback |
| Scripts de serviço | 37/37 | Validação e pastas sintéticas |
| Rescue E2E | 7/7 | mTLS, captura/restauração e clone sintético |
| Windows Agent E2E | 6/6 | Descoberta, pareamento, renovação e revogação |
| Arquivos E2E | 5/5 | Arquivos sintéticos |
| Diagnóstico HTTP E2E | 32/32 | Controller real, agente sintético mTLS, AI, aprovação e rollback |
| Go | PASS | Testes, vet, builds Windows fixture/Linux amd64/WinPE |

A suíte oficial também executou importação de mídia e administração de boot. Três avisos
preexistentes de nullability em `FeatureTests.cs` permanecem; não são do módulo novo.

## Compatibilidade de hosts

- Cliente MCP/CLI de referência: protocolo e tool calls comprovados pelas 90 verificações.
- Grok `1.0.41`: `MCP_DISCOVERY_PASS`, handshake `2025-06-18`, 15 tools; sem tool call de inferência.
- Codex `0.149.1`: tool call não testado por cota externa; nenhuma cobrança alterada.
- Claude Code `2.1.334`: tool call não testado por login expirado; nenhum login automático.
- Cursor, Copilot, Gemini, Cline, Roo, OpenCode e Ollama: sem evidência de tool call neste ambiente.
  CLI JSON continua disponível para qualquer host que execute ferramentas locais.

A matriz completa e as tentativas estão em `docs/AI-HOST-COMPATIBILITY.md`.

## Arquivos principais

- `src/server/SLT.Controller.Host/Diagnostics/`: políticas, perfis, persistência, análise, endpoints,
  redação, retenção e relatórios.
- `src/windows-agent/SLT.WindowsAgent/Diagnostics/`: contratos, provedores, jobs, energia e journal.
- `src/rescue-agent/internal/agent/diagnostics*`: coletores Linux/WinPE, lotes e validação.
- `src/ai-bridge/`: CLI, MCP, credenciais, transporte, ferramentas e onboarding.
- `src/desktop/SLT.Desktop.Wpf/`: painel, cofre, gráficos, modelos e diálogos.
- Testes: Controller, Windows, Bridge, Desktop, Go, E2E HTTP e harness opcional de hosts.
- Distribuição: solução, build/testes, empacotamento, Inno Setup e smoke dos pacotes.

## Limites e pendências reais

- Nenhum teste térmico em Acer Nitro 5 ou outro hardware físico foi executado. Não há diagnóstico
  físico, eficiência energética, temperatura máxima ou compatibilidade universal presumida.
- Coletores nativos e rollback precisam de homologação em VM/equipamento autorizado; os testes
  locais usam agentes/coletores falsos. O E2E HTTP comprova transporte/política, não sensor físico.
- Metas de <=2% CPU e <=150 MiB por cliente precisam de medição em VM/hardware; não foram inventadas.
- Temperatura package/potência/tensão/RPM/AGESA/EC ficam indisponíveis sem fonte documentada.
- Release/CI/portal/backup são registrados somente após sua execução e verificação.

Comandos de operação, revogação, recuperação manual e roteiro Acer: `docs/DIAGNOSTICO-REMOTO-IA.md`.

## Publicação verificada

- PR: https://github.com/mikerock12/slt-disk-manager/pull/22 — merge `9b8ba3f3a9f7bdaad5abb7c0fad05521a6df9ab5`.
- CI final do PR e da `main`, incluindo Build/ISO/PXE: SUCCESS (`48211016457`, `48211016501`, `48214693147`, `48214693074`).
- Release: https://github.com/mikerock12/slt-disk-manager/releases/tag/v0.1.0-beta.9 — 11 assets.
- `scripts/verify-release.py`: tamanhos e SHA-256 iguais aos digests do GitHub; ZIP portátil com 1739 entradas e Netboot com 16, CRC íntegro; agentes Rescue/WinPE com revisão `9b8ba3f` e `modified=false`.
- Servidor: 160.062.628 bytes, SHA-256 `2bc6e2a925e5b6b8699bf03699cd98608370769fae0a08b58064c5a5691dc0e0`.
- Cliente: 39.091.975 bytes, SHA-256 `03adbf7ef30a78a347cda4a10f03e172d6d33906374895109a5613913f4e1d52`.
- Portal: PR132 merge `a8f20ed`, Worker `647df949-b636-4586-ab86-3db3db42708c`; 70/70 testes/build/dry-run no deploy. Produção com páginas/catálogo beta.9, APIs com tamanhos/hashes exatos, dois downloads 302, privado 401 e app concorrente preservado.
- Revisão independente final: nenhum bypass remanescente nos quatro achados corrigidos; Controller 331/331, diagnóstico 54/54.

## Backup privado verificado

- Drive privado: 18 arquivos, 1.613.220.367 bytes; releitura de tamanho/SHA-256 em 18/18.
- Fonte+histórico da `main` `2fcc4a3`: 331 arquivos restaurados com hashes iguais; bundle clonado na mesma revisão e `git fsck` sem erro.
- Distribuição: os 11 assets oficiais, 1.484.079.163 bytes; CRC e revisões dos agentes preservados.
- Portal `f36f5e7`: 180 fontes restauradas/hashes iguais, site gerado e manifesto; bundle clonado/fsck.
- Nuvem: três pastas e arquivos/tamanhos confirmados no Drive autenticado; proprietário `eu`, acesso geral **Restrito** e somente o proprietário com acesso. Nenhuma permissão alterada.
- Recibos com detalhes ficam em `artifacts/` ignorado. Este registro é posterior ao backup e não muda os snapshots `2fcc4a3`/`f36f5e7` nele documentados.
