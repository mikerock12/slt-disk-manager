# Compatibilidade com hosts de IA

Atualizado em 2026-12-08. O suporte é por **capacidade**, não pela marca. MCP stdio e CLI JSON não exigem chave de API pelo SLT. Login, assinatura e custo da inferência são responsabilidade do host escolhido.

## Evidência independente de marca

- `tests/SLT.AiBridge.Tests`: **90/90** verificações com TLS fixado, processos reais CLI/MCP e fixture sintético. Inclui handshake nas revisões `2025-06-18`, `2025-03-26` e `2024-11-05`, descoberta das 15 ferramentas, chamada estruturada, cancelamento, stdout limpo, pin incorreto, escopos e códigos de saída.
- `tests/SLT.Controller.Tests --diagnostics-http`: **32/32** com Controller real em loopback, pareamento CSR/mTLS, agente sintético, sessão AI, jobs, métricas, proposta aprovada pelo administrador, rollback e revogação.
- Esse cliente de referência comprova o protocolo do SLT. Não é evidência de que cada produto comercial executou uma ferramenta.

## Hosts locais verificados neste ambiente

| Host | Versão detectada | Configuração MCP documentada pelo próprio CLI | Chamada de ferramenta pela marca | Método alternativo |
|---|---:|---|---|---|
| OpenAI Codex | `codex-cli 0.149.1` | `codex mcp` e overrides `mcp_servers` confirmados | `NOT_TESTED`: inferência bloqueada por cota externa em 2026-12-08; nenhum request ao SLT | CLI JSON |
| Claude Code | `2.1.334` | `claude mcp`, `--mcp-config` e `--strict-mcp-config` confirmados | `NOT_TESTED`: login expirou e não foi renovado automaticamente; nenhum request ao SLT | CLI JSON |
| Grok | `1.0.41` (`4220f3b224a6`) | `grok mcp add/list/doctor` confirmados | `MCP_DISCOVERY_PASS`: handshake `2025-06-18` e 15 tools, sem tool call por inferência | CLI JSON |
| Cursor | `3.33.34` | `--add-mcp` confirmado | `NOT_TESTED`; o CLI instalado não ofereceu nesta verificação um fluxo headless independente comprovado | CLI JSON ou uso no IDE |
| GitHub Copilot | Não detectado como CLI/extensão neste ambiente | Não verificado | `NOT_TESTED` | MCP no host compatível ou CLI JSON |
| Gemini CLI | Não instalado | Não verificado localmente | `NOT_TESTED` | CLI JSON |
| Cline | Não detectado | Não verificado | `NOT_TESTED` | MCP no IDE ou CLI JSON |
| Roo Code | Não detectado | Não verificado | `NOT_TESTED` | MCP no IDE ou CLI JSON |
| OpenCode | Não instalado | Não verificado | `NOT_TESTED` | CLI JSON |
| Ollama/modelos locais | Não instalado | Ollama é runtime de inferência, não uma prova de ferramentas MCP | `NOT_TESTED` | Host compatível com Ollama + MCP/CLI SLT |

A presença de `codex mcp`, `claude mcp`, `grok mcp` ou `--add-mcp` comprova somente a superfície de configuração. O estado `TOOL_CALL_PASS` exige processo da marca, chamada à fixture e evidência da rota correspondente. Um health check ou `tools/list` é apenas `MCP_DISCOVERY_PASS`.

## Tentativas

- 2026-12-08 / Codex `0.149.1`: houve duas tentativas inválidas de configuração do harness, depois uma execução real isolada. O host chegou a iniciar, mas a cota externa impediu inferência; nenhuma requisição foi feita ao SLT. Resultado: `NOT_TESTED` para tool call, sem mudança de cobrança.
- 2026-12-08 / Claude Code `2.1.334`: execução isolada recusou autenticação expirada antes de chamar o SLT. Resultado: `NOT_TESTED`; não houve login automático.
- 2026-12-08 / Grok `1.0.41`: configuração de projeto isolada, confiança restrita à fixture e `grok mcp doctor` real. Handshake `2025-06-18`, 15 ferramentas, `healthy=true`. Resultado: `MCP_DISCOVERY_PASS`; não houve tool call por inferência.

## Configuração por capacidade

O comando abaixo não edita configuração global e não declara compatibilidade da marca:

```powershell
slt-ai onboard --session GUID --capability mcp --host generic --executable "C:\CAMINHO\slt-ai.exe"
```

Para `cli` e `export`, o mesmo comando devolve instruções sem segredos. O painel sempre mostra `NOT_TESTED` para marcas, pois não lê evidências locais de testes de desenvolvimento em produção.

## Privacidade e limites

Os testes usam somente respostas sintéticas. O SLT não fornece nem copia tokens de login de OpenAI, Anthropic, Grok, GitHub ou outros. Inferência externa pode transmitir os dados que o host consulta; use fixture, modo local ou relatório revisado. A ausência de um host nesta máquina não impede o funcionamento do painel, da CLI ou do MCP de referência em outra instalação.
