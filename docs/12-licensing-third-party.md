# Licenças e redistribuição

iPXE no pacote netboot: fonte oficial fixada no commit
`efd0b257a924f7c83cfcf27dfbf3e3ee7df7adac` de
https://github.com/ipxe/ipxe. O build inclui `COPYING`, tar da fonte exata,
script EMBED e instrução de CONSOLE_SERIAL somente no BIOS (EFI mantém console
nativo para evitar duplicar caracteres sob OVMF). Não aplica a licença do
SLT a esses binários; termos GPL e demais permissões estão no COPYING upstream.
Os loaders não têm cadeia Secure Boot homologada. Não há código/payload Microsoft
no pacote netboot desta fase.

O proprietário ainda não escolheu licença comercial/open-source. O repositório
público publica o código com direitos reservados; não atribuir MIT/GPL ao código
do projeto sem decisão explícita do proprietário.

.NET runtime: licença e avisos oficiais acompanham o pacote em
`docs/licenses/DotNet-LICENSE.txt` e `DotNet-ThirdPartyNotices.txt`.
Microsoft.Data.Sqlite e SQLitePCLRaw:
consulte os pacotes fixados no csproj; dependência SQLite nativa atualizada para
2.1.12 após detecção de advisory na versão 2.1.11.

Rescue/WinPE Go usam somente biblioteca padrão; a licença do runtime está em
`docs/licenses/Go-LICENSE.txt`. Debian/live-build e ferramentas
`smartmontools`, GNU ddrescue, Partclone, rsync e outros têm licenças próprias,
incluindo GPL. A ISO de laboratório é construída com pacotes oficiais Debian e
o código deste repositório. O build registra versões, índice de fontes por versão
e avisos de copyright; esses registros acompanham a evidência de CI. Licenças dos
pacotes também estão em `/usr/share/doc` no sistema Live. Distribuição comercial
e eventual oferta de código correspondente continuam sujeitas à revisão do proprietário.

Não são distribuídos Windows, WinPE, WIM, ISO Microsoft, chaves de ativação ou
drivers Windows de fabricantes. O firmware Linux fornecido pelos pacotes Debian
acompanha a ISO sob as respectivas licenças. O operador fornece mídia Windows e licenças legítimas. Os perfis
documentados não contornam criptografia, Secure Boot nem ativação.

## Ferramentas embutidas no pacote Windows

- `server/tools/7-Zip`: 7-Zip (Igor Pavlov), GNU LGPL com cláusulas BSD e restrição
  unRAR em `License.txt`, copiado da instalação oficial do ambiente de build e usado
  só para ler ISO/WIM/ESD importadas pelo operador e extrair `MBR2GPT.EXE` dessa mídia.
- `client/tools/smartmontools`: `smartctl.exe` 7.5, GNU GPL versão 2 ou posterior
  (`COPYING.txt`), extraído do instalador oficial
  `smartmontools-7.5.win32-setup.exe` cujo SHA256 é fixado em
  `scripts/package-release.ps1`. Código-fonte correspondente:
  https://github.com/smartmontools/smartmontools/releases/tag/RELEASE_7_5.
- O runtime .NET autocontido inclui o runtime C++ que ele usa; o UCRT vem do Windows
  10/11 e é conferido pelo instalador. Nenhum virtualizador é instalado ou necessário.

## Diagnóstico remoto e AI Bridge (beta.9)

- O MCP/CLI usa somente BCL/.NET 10 e implementação própria de JSON-RPC stdio; nenhum SDK ou
  fornecedor de IA é embutido. A credencial local usa DPAPI do sistema e ACL do usuário.
- `System.Management` 10.0.0 é usado pelo agente Windows para CIM/WMI, sob os avisos .NET
  incluídos no pacote. PDH, powrprof, Event Log e powercfg são componentes do Windows.
- Não há LibreHardwareMonitor, HWiNFO, NVML, drivers OEM, OpenSSH ou binários proprietários de
  sensores adicionados automaticamente. Smartmontools continua coberto pela seção acima.
- Hosts de IA, modelos e serviços externos não são redistribuídos. Suas licenças, credenciais,
  custos e transmissão de dados permanecem fora do pacote SLT e sob responsabilidade do operador.
