# Diagnóstico remoto e integração com IA

Recurso opt-in da beta.9. O SLT funciona sem IA, internet, assinatura ou chave de LLM. A inferência pode ser local ou externa; o SLT não controla o que o host escolhido transmite ao fornecedor. Revise a exportação antes de compartilhar.

## Início rápido

1. Pareie o computador pelo fluxo normal e confira o código na tela do cliente.
2. Abra **Diagnóstico remoto e IA**. Em **Visão geral e execuções**, escolha dispositivo, perfil, duração e intervalo.
3. Para operar sem IA, marque a autorização e clique **Iniciar diagnóstico de leitura**. A abertura da página, sozinha, não consulta sensores.
4. Para usar IA, abra **Sessões de IA**, escolha um único dispositivo, finalidade, operador, prazo e escopos. O padrão é 60 minutos, leitura e diagnóstico leve; propor mudanças é um escopo separado, desmarcado por padrão.
5. Marque o consentimento e crie a sessão. O segredo é devolvido uma vez ao painel e salvo em `%LOCALAPPDATA%\SLT Disk Manager\AI\sessions\<ID>.json`, com DPAPI CurrentUser e ACL só do usuário. O Controller guarda somente SHA-256.
6. Na guia do host, copie a configuração sem credenciais. Ajuste o caminho se necessário. Nenhuma configuração global de terceiros é alterada pelo SLT.

O arquivo contém endpoint e pin públicos, além do token criptografado. Um processo malicioso na mesma conta pode tentar usar a sessão enquanto ela estiver válida. Use conta dedicada quando possível, prazo curto e revogação ao terminar.

## MCP stdio

Configuração genérica:

```json
{
  "mcpServers": {
    "slt-disk-manager": {
      "command": "C:\\CAMINHO\\SLT Disk Manager\\ai-bridge\\slt-ai.exe",
      "args": ["mcp", "--session", "GUID_DA_SESSAO"]
    }
  }
}
```

Não acrescente token, bearer, pin administrativo ou caminho de `connection.json`. O Bridge lê o arquivo protegido pelo ID. Stdout é reservado ao JSON-RPC; logs sanitizados usam stderr. São negociadas as revisões MCP `2025-06-18`, `2025-03-26` e `2024-11-05`.

As 15 ferramentas cobrem sessão, dispositivos, inventário, energia, sensores, execuções, jobs, métricas, processos, eventos, achados, propostas e relatórios. Não existem shell, leitura/escrita genérica de arquivos, aprovação, download de URL, escrita de registro ou obtenção do token administrativo.

## CLI universal

```powershell
slt-ai session status --session GUID --json
slt-ai devices list --session GUID --json
slt-ai inventory get --session GUID --device DEVICE_ID --json
slt-ai diagnostics start --session GUID --device DEVICE_ID --profile thermal_idle --json
slt-ai jobs status --session GUID --job JOB_ID --json
slt-ai metrics query --session GUID --run RUN_ID --metric cpu.package.temperature --aggregation P95 --json
slt-ai actions propose --session GUID --device DEVICE_ID --action cpu_boost_disable --ac true --dc true --reason "Comparar temperatura" --run RUN_ID --json
slt-ai reports export --session GUID --run RUN_ID --format json --output relatorio.json
```

`--credential-file CAMINHO` permite entrega protegida em automação; o arquivo continua DPAPI e precisa ser criado pelo fluxo local autorizado. Não existe opção para passar token em texto. Saída operacional é sempre um envelope JSON com `schemaVersion`, `requestId`, `status`, `data`, `warnings`, `error` e `evidenceIds`.

Códigos de saída: `0` sucesso; `1` falha; `2` parâmetros; `3` sessão/credencial; `4` proibido; `5` indisponível/TLS; `6` timeout; `7` falha de job. Diagnóstico retorna IDs assíncronos; consulte o job/run em vez de presumir conclusão.

Hosts sem ferramentas locais podem receber um relatório sanitizado manualmente. Em **Propostas**, **Importar proposta JSON** cria apenas uma proposta pendente; importação não aprova nem executa. Modelo:

```json
{
  "deviceId": "GUID",
  "actionId": "cpu_boost_disable",
  "parameters": {"ac": true, "dc": true, "testDurationSeconds": 60},
  "reason": "Comparar temperatura no mesmo ambiente",
  "evidenceIds": [],
  "runId": "GUID_DA_EXECUCAO"
}
```

## Perfis e telemetria

- `general_health`: inventário, energia, recursos, processos e eventos.
- `thermal_idle`: temperatura, potência, frequência, carga, GPU e ventoinhas sem gerar carga.
- `power_efficiency`: plano, AC/DC e parâmetros disponíveis.
- `gpu_idle`: atividade de GPU; a fase explícita informa quando a consulta pode despertar dGPU.
- `performance`, `stability`, `storage_health` e `custom_readonly`.

Amostras têm unidade, fonte, sensor, qualidade, sequência, UTC e tempo monotônico. `null`, `UNSUPPORTED`, `PERMISSION_DENIED`, `ERROR` e `STALE` não viram zero. Frequência solicitada e efetiva não são confundidas; watts não são inferidos de utilização. Ausência de RPM não prova ventoinha parada.

Windows usa CIM/WMI, contadores PDH em inglês, powrprof/powercfg por GUID, processos sem linha de comando, canais de eventos permitidos e smartctl já distribuído. O inventário seletivo inclui firmware, Windows, CPU/GPU/RAM, Windows Update, Defender, NitroSense e drivers relevantes. Linux Rescue lê hwmon, thermal, `/proc/stat`, cpufreq, powercap, DMI e SMART quando disponíveis. WinPE anuncia somente o que o ambiente reduzido implementa.

LibreHardwareMonitor não é instalado silenciosamente: driver de kernel, compatibilidade HVCI e cobertura em hardware ainda não foram homologados. Temperatura de package, voltagens, potência, AGESA/EC e RPM ficam indisponíveis quando não houver provedor seguro. Não desative antivírus, HVCI, Secure Boot, TPM ou criptografia para obter sensores.

## Propostas, aprovação e rollback

A IA somente propõe. O Controller consulta estado recente de energia, calcula o risco e amarra dispositivo, ação, parâmetros, evidências, motivo e prazo a um SHA-256. A aprovação existe somente no painel administrativo.

1. Em **Propostas**, revise evidências, antes/depois, impacto e prazo.
2. A janela começa sem consentimento e sem desafio preenchido; Enter não aprova.
3. Digite a frase contextual exata e aprove somente aquele payload.
4. O agente revalida o estado e grava journal privado com flush antes de mudar. Ele duplica o plano de energia, altera apenas a cópia, ativa e lê de volta.
5. Com provedor de métricas, o teste reúne fases A/B/A e suas agregações. O plano original é restaurado e a cópia temporária é removida somente depois de confirmar que não está ativa.
6. Execução e restauração aparecem separadamente. `ROLLBACK_REQUIRED`, `ROLLBACK_FAILED` e conflito externo exigem intervenção; nunca são exibidos como `COMPLETED`.

Para teste sem IA, selecione uma execução com suporte a boost e use **Propor teste de boost sem IA…**. Tornar uma alteração permanente exige outro fluxo e outra aprovação; o teste temporário não faz isso.

### Recuperação manual

Em falha de rede, crash ou reinício, o agente tenta restaurar pelo journal local sem reexecutar a alteração. Se outro plano foi ativado externamente, ele não sobrescreve a decisão do usuário. Confira no painel o estado e, no computador afetado, use `powercfg /getactivescheme` e a interface normal do Windows para confirmar/restaurar o plano original identificado no relatório. Não apague journals nem repita o job para forçar restauração.

## Encerramento, retenção e relatórios

**Encerrar sessão IA** revoga a credencial, cancela coletas e remove o arquivo protegido do usuário. Se o cliente estiver offline, rollback pode ficar pendente. Renovação ocorre somente no painel. Desinstalar não substitui revogar; encerre as sessões antes de descartar o servidor. A desinstalação preserva estado e repositório.

Relatórios JSON, CSV e HTML contêm cobertura, fontes, evidências, achados, limitações e ações/rollback. HTML é autocontido, sem script ou conteúdo remoto; PDF pode ser gerado pela impressão local. Na prévia/exportação JSON, selecione se deseja incluir amostras, eventos e ações. Nenhum upload ou backup operacional em nuvem é automático. Excluir uma execução exige confirmação e mantém a auditoria mínima.

A retenção de diagnóstico usa 7 dias para amostras, 90 dias para execuções/relatórios e 180 dias para metadados mínimos de sessão, com limpeza horária. Limites: 100 MiB por run e 2 GiB no total. Imagens e outros módulos mantêm suas políticas próprias.

## Acer Nitro 5 AN515-45 (N20C1) — homologação térmica

Execute somente com o equipamento e o responsável disponíveis e autorizados. Não use o servidor de desenvolvimento como cliente de teste.

1. Confirme SKU completo, CPU, GPU, BIOS, Windows, drivers AMD/NVIDIA e NitroSense. O chassi não comprova Ryzen 5/7 nem GPU. Registre temperatura ambiente somente se informada/medida.
2. Meça fase pós-boot e fase estabilizada. `IDLE_NOT_REACHED` indica CPU média acima do critério operacional de 5% ou atividade persistente; não é regra do fabricante.
3. Use janela de 5–10 minutos, sem stress. Analise mediana, P95, tendência, potência e frequência efetiva com a fonte identificada.
4. Compare AC/DC somente se a bateria estiver saudável e o técnico fizer a troca física segura. O SLT não simula nem automatiza a retirada do carregador.
5. Separação iGPU/dGPU e consulta direta são explícitas; uma consulta pode acordar a dGPU.
6. Se houver suporte, proponha desativação temporária de boost em plano duplicado, aprove e compare A/B/A nas mesmas condições. Não use “99% de máximo” como equivalente universal.
7. Atualizações de BIOS, firmware, drivers e NitroSense não são automáticas. Exija fonte oficial para SKU/OS e autorização separada.
8. Temperatura alta com potência baixa medida levanta hipóteses de contato, pasta/pads, heatpipe, poeira e ventilação; somente inspeção física pode confirmar. Linux Live/Rescue é isolamento com drivers/cargas diferentes, não prova isolada.

Não há homologação física do Acer nesta implementação. Consulte `AI-HOST-COMPATIBILITY.md` e `PENDENCIAS.md` para evidências e bloqueios atuais.
