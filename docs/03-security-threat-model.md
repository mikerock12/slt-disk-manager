# Modelo de ameaças — diagnóstico remoto e IA

Escopo: painel, Controller, Bridge local, agentes Windows/Rescue/WinPE e dados de diagnóstico. A descoberta e o nome do host/modelo de IA não são fatores de autenticação.

| Ameaça | Controle obrigatório | Resíduo/limite |
|---|---|---|
| IA ou script usa credencial administrativa | Namespaces e tokens separados; admin e AI rejeitam credenciais cruzadas | Comprometimento da conta local do operador continua risco |
| Sessão acessa outro cliente/run/job | Allowlist e autorização por objeto em cada endpoint; dispositivo também vinculado ao certificado do agente | Testes de isolamento são obrigatórios em toda mudança |
| Token vaza em configuração/log | Apenas hash no Controller; DPAPI/ACL no host; ID não secreto no MCP; redação de logs | Malware na mesma conta pode invocar a sessão enquanto válida |
| IA executa shell, script ou comando sugerido por log | Catálogo fechado de tools/jobs; nenhum campo de comando; validação server/agent | Outras ferramentas do host de IA ficam fora do controle SLT e devem ser configuradas pelo operador |
| Prompt injection em evento/sensor | Conteúdo marcado como dado não confiável, canais/campos permitidos, redação e nenhuma execução | O host de IA também deve tratar tool output como não confiável |
| Mudança de energia sem consentimento | IA só propõe; painel aprova payload/hash com challenge; agente revalida e faz journal | Intervenção externa pode gerar conflito e exigir restauração manual |
| Falha/reboot durante teste | Journal com flush, watchdog/prazo, restauração local e readback; estado pendente honesto | Hardware sem powercfg compatível não recebe ação |
| Exposição pela LAN/internet | `/ai/v1` e admin só loopback, Host local, TLS pin; agentes mTLS; sem listener/túnel novo | Configuração incorreta fora do produto não é impedida |
| Coletor trava ou consome recursos | Timeout, limites, cancelamento, teardown, uma coleta por job e degradação parcial | Metas de overhead precisam ser medidas por plataforma |
| Dados pessoais em processos/eventos/relatórios | Sem linha de comando/caminhos; canais e lookback limitados; sanitização e escape HTML | Revisão antes de compartilhar com inferência externa continua necessária |
| Sensor ausente vira diagnóstico falso | `null`, qualidade e limitações explícitas; regras explicáveis | Nenhum software confirma defeito mecânico sem inspeção |
| Dependência/driver de sensor introduz risco | Versões fixadas, licença e segurança revisadas; provedor falho não derruba heartbeat; sem desativar HVCI/antivírus | Cobertura varia; hardware físico exige homologação separada |

Operações R4 — BIOS/firmware flash, desativação de segurança/criptografia, senhas, arquivos pessoais, reset, clone/formatação e escrita bruta — não são ferramentas deste módulo. A existência desses fluxos em outras partes do produto não concede autorização à sessão AI.
