# Testes e evidências

Executados nesta máquina Windows em 2026-10-26:

- Build da solução: 0 erros/avisos.
- Controller: 37 checks sintéticos de identidade, autorização, assinatura,
  confirmação, locks, integridade, geometrias, reinício, auditoria e backup SQLite.
  Inclui regressões de limpeza com arquivo bloqueado e após liberação do handle;
  falha de limpeza preserva a pasta com aviso em vez de gerar exceção sem tratamento.
- Windows client: 24 checks de assinatura, pin, URI privada, replay e SMART.
- Windows client E2E: 4 cenários reais entre processos (HTTPS, CSR/mTLS/inventário,
  tarefa assinada após reinício, revogação). Duas unidades locais foram apenas lidas.
- Rescue Go: 5 testes com subcenários e vet; fixture de 4 MiB+512 bytes capturada e
  restaurada com igualdade completa. Compilação Linux amd64 e Windows fixture.
- Integração .NET↔Go: 6 cenários, incluindo exclusão de segunda instância e ciclo
  captura/verificação/restauração com 2 chunks via HTTPS/mTLS reais.
- Scripts PowerShell e bash: validação sintática; scripts de instalação de serviço
  não instalados no sistema durante os testes.
- Auditoria NuGet com NU1901–NU1904 como erro: passou após atualização SQLite.

Os harnesses .NET são executáveis de verificação (`dotnet run`), não suites xUnit.
Retornam exit code diferente de zero em falhas. CI chama explicitamente cada um.

Comandos reproduzíveis:

```powershell
./scripts/build.ps1 -Configuration Debug
./scripts/test-all.ps1 -Integration
```

O Windows usa SChannel e requer chaves importadas em container compatível; testes
em sandbox podem falhar por restrição de criptografia/rede. A integração real foi
executada com acesso normal aos serviços Windows, sem desativar pin de certificado.

Ainda não executados: UI visual completa (lançamento pela ferramenta de UI
travou), boot de ISO, VMs UEFI/Windows/Linux, queda de energia durante escrita,
matriz física SATA/NVMe/RAID/Secure Boot e primeiro boot após clone/deployment.
Não confundir sucesso nos fixtures com homologação desses cenários.

## Beta.7

- `tests/SLT.Controller.Tests`: descoberta, código curto (vetor comum às três
  implementações), ticket do modo SLT, renovação de certificado e `FORMAT_DISK`.
- `tests/SLT.WindowsAgent.Tests`: descoberta, validação do roteiro de boot, preparação
  da partição EFI com executor de comandos falso e pasta temporária. O arquivo
  `tests/fixtures/slt-mode-boot.ipxe` é o roteiro que o servidor gera e o cliente valida.
- `tests/integration/windows-agent-e2e.ps1`: servidor e cliente reais em loopback,
  incluindo descoberta e código curto sem endereço nem pin.
- `tests/integration/server-setup-tests.ps1`: scripts de serviço em modo de validação,
  a partir do PowerShell de 32 e de 64 bits, e migração de repositório em pastas
  sintéticas. Não lê nem altera serviços reais.
- `tests/integration/installer-smoke.ps1`: atalhos, alvo, argumentos e bit de elevação.
  Recusa rodar em um computador que tenha o SLT instalado.
- Go: `TestAdaptiveLinuxFormatDiskOnSyntheticFiles` usa sfdisk/mkfs reais em arquivos.
- `rescue/pxe/test-netboot-vm.py`: além do PXE BIOS/UEFI, o cenário **modo SLT** (VM
  UEFI iniciando pela partição EFI, pareamento por ticket, formatação de disco sintético
  por ordem do servidor) e o cenário **ProxyDHCP** (DHCP sem opções de boot).
- O Controller aceita `--lab-rescue-source <arquivo>` apenas para esse laboratório.

## Beta.9 — diagnóstico remoto, MCP e CLI

Em 2026-12-08, o build Debug e `scripts/test-all.ps1 -Integration` com PowerShell 7 terminaram
com código 0. Resultados locais (fixtures/arquivos sintéticos; não são homologação física):

- Controller: **325/325**, incluindo 48 testes de sessões, isolamento, ingestão, propostas,
  métricas, expiração/revogação, relatórios e compatibilidade com agentes antigos.
- Windows Agent: **90/90**, incluindo sanitização, provedores parciais, SMART, lotes, energia,
  readback, A/B/A, cancelamento, drift, journal, restart e rollback idempotente.
- AI Bridge: **90/90**, com processos CLI/MCP reais, TLS pinado, três revisões de protocolo,
  15 tools, cancelamento, stdout limpo, escopos, timeout, pin incorreto e códigos de saída.
- Desktop: **100/100**, incluindo painel, DPAPI/ACL, configuração sem segredos, aprovação,
  downsampling, dados ausentes e estados reais.
- Network Boot: **113/113**; scripts de instalação: **37/37** em validação/pastas sintéticas.
- E2E: Rescue **7/7**, agente Windows **6/6**, arquivos **5/5**, mídia e administração de boot.
- Diagnóstico HTTP: **32/32** com Controller real, CSR/mTLS, agente sintético, sessão AI,
  métricas, relatório, proposta/aprovação administrativa, rollback e revogação.
- Go: testes, vet e builds Windows fixture/Linux amd64/WinPE passaram.

Hosts: Grok `1.0.41` fez handshake MCP `2025-06-18` e descobriu 15 ferramentas. Codex
`0.149.1` não executou tool call por cota externa; Claude `2.1.334` estava com login expirado.
Nenhum segredo de login foi copiado. Detalhes em `AI-HOST-COMPATIBILITY.md`.

O teste opcional `tests/integration/ai-hosts-e2e.ps1` usa fixture DPAPI e configuração isolada;
não faz parte da suíte padrão nem exige inferência no CI. Hardware Acer, sensores físicos,
overhead e recuperação de energia em equipamento real permanecem pendentes.
