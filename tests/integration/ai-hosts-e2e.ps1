[CmdletBinding()]
param([string]$Hosts='all',[int]$TimeoutSeconds=180)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$work=Join-Path $root ('runtime/ai-hosts-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work -Force | Out-Null
$tests=Join-Path $root 'tests/SLT.AiBridge.Tests/bin/Debug/net10.0/SLT.AiBridge.Tests.dll'
if(-not(Test-Path -LiteralPath $tests)){throw 'Execute dotnet build tests/SLT.AiBridge.Tests antes.'}
function Invoke-External([string]$Executable,[string[]]$Arguments,[string]$Name,[hashtable]$Environment=@{}){
    $stdout=Join-Path $work ($Name+'.stdout.log'); $stderr=Join-Path $work ($Name+'.stderr.log')
    $start=[Diagnostics.ProcessStartInfo]::new(); $start.FileName=$Executable; $start.UseShellExecute=$false
    $start.RedirectStandardOutput=$true; $start.RedirectStandardError=$true; $start.WorkingDirectory=$work
    foreach($argument in $Arguments){$start.ArgumentList.Add($argument)}
    foreach($item in $Environment.GetEnumerator()){$start.Environment[$item.Key]=$item.Value}
    $process=[Diagnostics.Process]::new(); $process.StartInfo=$start
    [void]$process.Start(); $outTask=$process.StandardOutput.ReadToEndAsync(); $errTask=$process.StandardError.ReadToEndAsync()
    if(-not $process.WaitForExit($TimeoutSeconds*1000)){$process.Kill($true);$process.WaitForExit();$process.Dispose();throw "$Name excedeu timeout."}
    $stdoutText=$outTask.GetAwaiter().GetResult();$stderrText=$errTask.GetAwaiter().GetResult()
    [IO.File]::WriteAllText($stdout,$stdoutText);[IO.File]::WriteAllText($stderr,$stderrText)
    $code=$process.ExitCode;$process.Dispose();return $code
}
function Requests-Count{
    $file=Join-Path $work 'requests.json';if(-not(Test-Path -LiteralPath $file)){return 0}
    return @((Get-Content -LiteralPath $file -Raw|ConvertFrom-Json)|Where-Object {$_.path -eq '/ai/v1/session'}).Count
}
$server=$null
try {
    $server=Start-Process -FilePath 'dotnet' -ArgumentList @($tests,'--fixture-server',$work) -WorkingDirectory $work -RedirectStandardOutput (Join-Path $work 'fixture.out.log') -RedirectStandardError (Join-Path $work 'fixture.err.log') -PassThru -WindowStyle Hidden
    $fixtureFile=Join-Path $work 'fixture.json'
    for($i=0;$i -lt 100 -and -not(Test-Path -LiteralPath $fixtureFile);$i++){Start-Sleep -Milliseconds 100}
    if(-not(Test-Path -LiteralPath $fixtureFile)){throw 'Fixture MCP não iniciou.'}
    $fixture=Get-Content -LiteralPath $fixtureFile -Raw|ConvertFrom-Json
    $results=@()
    $selected=@($Hosts.Split(',', [StringSplitOptions]::RemoveEmptyEntries)|ForEach-Object {$_.Trim().ToLowerInvariant()})
    if($selected -contains 'all'){$selected=@('codex','claude','grok')}
    foreach($hostName in $selected){if($hostName -notin @('codex','claude','grok')){throw "Host desconhecido: $hostName"}}
    foreach($hostName in $selected){
        $command=Get-Command $hostName -ErrorAction SilentlyContinue
        if(-not $command){$results+=[pscustomobject]@{host=$hostName;version=$null;method='MCP stdio';status='NOT_INSTALLED';toolCall=$false};continue}
        $version=(& $command.Source --version 2>&1|Select-Object -First 1).ToString().Trim()
        $before=Requests-Count
        $status='NOT_TESTED';$toolCall=$false;$method='MCP stdio'
        try {
            if($hostName -eq 'codex'){
                $cli=@('exec','--ephemeral','--json','--sandbox','read-only','--skip-git-repo-check','--ignore-user-config','--ignore-rules','-C',$work)
                $cli+=@('-c','mcp_servers.slt-disk-manager.command="dotnet"','-c',("mcp_servers.slt-disk-manager.args="+(@($fixture.bridgePath,'mcp','--session',$fixture.sessionId,'--credential-file',$fixture.credentialFile)|ConvertTo-Json -Compress)))
                $cli+='Use exatamente a ferramenta MCP slt_session_info uma vez. Não use shell, arquivos ou web. Responda somente com o status e os escopos sintéticos recebidos.'
                $code=Invoke-External $command.Source $cli 'codex-exec'
                $toolCall=(Requests-Count) -gt $before
                $status=if($code -eq 0 -and $toolCall){'TOOL_CALL_PASS'}else{'TOOL_CALL_FAILED'}
            } elseif($hostName -eq 'claude'){
                $config=@{mcpServers=@{'slt-disk-manager'=@{command='dotnet';args=@($fixture.bridgePath,'mcp','--session',$fixture.sessionId,'--credential-file',$fixture.credentialFile)}}}|ConvertTo-Json -Depth 8 -Compress
                $cli=@('-p','--restricted','--mcp-config',$config,'--strict-mcp-config','--allowedTools','mcp__slt-disk-manager__slt_session_info','--permission-mode','dontAsk','--output-format','json','--no-session-persistence','Use exatamente a ferramenta MCP slt_session_info uma vez. Não use shell, arquivos ou web. Responda somente com o status e os escopos sintéticos recebidos.')
                $code=Invoke-External $command.Source $cli 'claude-exec'
                $toolCall=(Requests-Count) -gt $before
                $status=if($code -eq 0 -and $toolCall){'TOOL_CALL_PASS'}else{'TOOL_CALL_FAILED'}
            } elseif($hostName -eq 'grok'){
                $code=Invoke-External $command.Source @('mcp','add','--scope','project','slt-disk-manager','--','dotnet',$fixture.bridgePath,'mcp','--session',$fixture.sessionId,'--credential-file',$fixture.credentialFile) 'grok-add'
                if($code -ne 0){throw 'Configuração MCP do Grok falhou.'}
                $code=Invoke-External $command.Source @('--trust','mcp','doctor','--json','slt-disk-manager') 'grok-doctor'
                $toolCall=$false
                $method='MCP stdio doctor/discovery'
                $doctorOutput=Get-Content -LiteralPath (Join-Path $work 'grok-doctor.stdout.log') -Raw
                $status=if($code -eq 0 -and $doctorOutput.Contains('"healthy": true') -and $doctorOutput.Contains('"handshake OK"')){'MCP_DISCOVERY_PASS'}else{'MCP_DISCOVERY_FAILED'}
            }
        } catch {$status=if($status -eq 'NOT_TESTED'){'NOT_TESTED_ERROR'}else{$status};$method+='; '+$_.Exception.Message}
        $results+=[pscustomobject]@{host=$hostName;version=$version;method=$method;status=$status;toolCall=$toolCall}
    }
    $evidence=Join-Path $work 'evidence.json'
    $results|ConvertTo-Json -Depth 5|Set-Content -LiteralPath $evidence -Encoding utf8
    $results|Format-Table -AutoSize|Out-String|Write-Output
    Write-Output "Evidência sintética: $evidence"
    if($results.status -match 'FAILED|ERROR'){exit 2}
} finally {
    if($server -and -not $server.HasExited){$server.Kill($true);$server.WaitForExit()}
    if($server){$server.Dispose()}
}
