# ADR 006 — Diagnóstico remoto, sessões de IA e Bridge MCP/CLI

Data: 2026-12-07 • Estado: aceito para implementação

## Contexto

A bancada precisa correlacionar telemetria real de vários computadores e permitir que agentes de IA locais usem essas evidências sem receber administração irrestrita. O produto também precisa continuar útil sem IA, internet ou chave de fornecedor.

## Decisões

1. **Canal existente.** Windows, Rescue e WinPE continuam usando polling HTTPS com pin, certificado individual mTLS, planos RSA assinados, validade, ledger e resultados. Novos jobs `DIAG_*` são tipados e só são entregues a agentes que anunciam a capacidade correspondente.
2. **Bridge local.** `src/ai-bridge` contém `slt-ai`, um executável .NET sem dependência de fornecedor. `mcp` implementa JSON-RPC 2.0 por stdio, com uma mensagem UTF-8 por linha; stdout é exclusivo do protocolo e logs sanitizados usam stderr. A CLI usa as mesmas chamadas `/ai/v1` e envelope JSON versionado.
3. **Sem listener adicional.** `/ai/v1` usa o listener HTTPS atual, mas aceita somente conexão loopback, Host local e credencial de sessão AI. A API administrativa e a AI não aceitam as credenciais uma da outra. Não há SSH, endpoint de comando, leitura/escrita genérica de arquivos ou acesso direto ao banco.
4. **Identidade e entrega.** O painel cria a sessão após consentimento. O Controller devolve a credencial opaca uma única vez ao operador local e guarda apenas SHA-256. O painel a protege com DPAPI do usuário atual e ACL privada; configurações MCP contêm somente o ID não secreto da sessão. Um arquivo explícito protegido é alternativa para automação e testes.
5. **Autorização em toda chamada.** Sessão, dispositivo, escopo, validade, revogação, job, run, proposta e relatório são verificados no Controller. O agente valida novamente assinatura, identidade, prazo, nonce e parâmetros. Renovação e aprovação existem somente na API administrativa usada pelo painel.
6. **Leitura por padrão.** Perfis são passivos, sem stress. Consultas que podem despertar GPU são uma fase/capacidade explícita. Resultados `UNSUPPORTED`, `PERMISSION_DENIED` e `PARTIAL` preservam a ausência de dados.
7. **Mudança reversível.** IA apenas propõe. O painel aprova o hash do plano exato com frase contextual vazia por padrão. O agente grava journal com flush antes da mudança, usa plano de energia duplicado, faz readback, restaura o plano original e informa restauração separadamente. Recuperação local não depende do Bridge nem do Controller.
8. **Dados e relatórios.** Métricas têm unidade, fonte, qualidade, sequência e tempo. Regras locais geram hipóteses com evidências, sem porcentagens de certeza. Relatórios JSON/CSV/HTML são sanitizados; HTML não contém conteúdo remoto ou script.
9. **Compatibilidade por evidência.** MCP stdio e CLI JSON são as interfaces universais. Nomes comerciais só são marcados como testados após chamada real na versão registrada; documentação oficial sem teste fica identificada como tal.
10. **Ownership multiagente.** O coordenador mantém contratos, Controller, integração e entrega. Windows, Desktop e Rescue mantêm seus diretórios. O agente Bridge mantém somente `src/ai-bridge/` e `tests/SLT.AiBridge.Tests/`.

## Consequências

- O cliente antigo continua funcional e não recebe jobs desconhecidos.
- Um processo malicioso na mesma conta do técnico pode tentar usar o arquivo DPAPI; a sessão curta, os escopos e a revogação limitam o impacto. Conta dedicada continua recomendada quando disponível.
- Sensores dependem de interfaces realmente expostas pelo SO/hardware. Ausência de sensor nunca será convertida em zero ou em diagnóstico físico conclusivo.
- R3 (stress, reinício, driver/ferramenta) e R4 (BIOS, proteções, arquivos pessoais, shell e escrita bruta) permanecem fora da automação desta entrega.
