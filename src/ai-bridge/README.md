# SLT AI Bridge

`slt-ai` é o bridge local e independente de fornecedor entre agentes compatíveis com ferramentas
e o Controller SLT. Não abre listener, não contém modelo e não exige chave de IA.

- `slt-ai mcp --session GUID`: MCP stdio, JSON-RPC 2.0 por linha, stdout exclusivo do protocolo.
- `slt-ai ... --json`: CLI com envelope versionado e códigos de saída 0–7.
- `slt-ai onboard --session GUID --capability mcp|cli|export`: instruções sem segredos.
- `slt-ai --help`: catálogo de comandos.

A credencial vem do painel e é lida de `%LOCALAPPDATA%\SLT Disk Manager\AI\sessions\GUID.json`.
DPAPI CurrentUser protege o segredo e a ACL restringe ao usuário. `--credential-file` seleciona
outro arquivo protegido; não existe argumento de token. HTTPS usa loopback e pin SHA-256, sem
redirect ou proxy.

O catálogo tem 15 tools tipadas. Não há shell, arquivos genéricos, aprovação, URL arbitrária ou
token administrativo. O Controller continua validando sessão, dispositivo, escopo, objeto, job,
validade e revogação em cada chamada.

Testes:

```powershell
dotnet run --project tests/SLT.AiBridge.Tests
```

O teste opcional de marcas, `tests/integration/ai-hosts-e2e.ps1`, depende dos hosts instalados e
não integra o pipeline obrigatório. Consulte `docs/AI-HOST-COMPATIBILITY.md` para evidências e
limites. O guia do operador está em `docs/DIAGNOSTICO-REMOTO-IA.md`.
