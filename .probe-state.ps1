$ErrorActionPreference = 'Stop'

$inst = Get-Content (Join-Path $env:USERPROFILE '.codebuddy\ide-acp\20072.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', ($inst.socket -replace '^\\\\\.\\pipe\\',''), [System.IO.Pipes.PipeDirection]::InOut)
$pipe.Connect(8000)

$utf8 = New-Object System.Text.UTF8Encoding($false)
$reader = New-Object System.IO.StreamReader($pipe, $utf8)
$writer = New-Object System.IO.StreamWriter($pipe, $utf8)
$writer.AutoFlush = $true
$writer.NewLine = "`n"

$script:id = 0

function Send-Req([string]$method, $params) {
    $script:id++
    $msg = @{ jsonrpc = '2.0'; id = $script:id; method = $method; params = $params } | ConvertTo-Json -Depth 20 -Compress
    $writer.WriteLine($msg)
    return $script:id
}

function Read-UntilId([int]$wantId, [int]$timeoutMs = 15000) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $timeoutMs) {
        $t = $reader.ReadLineAsync()
        if (-not $t.Wait(2000)) { continue }
        $line = $t.Result
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        try { $o = $line | ConvertFrom-Json } catch { continue }
        if ($o.id -eq $wantId) { return $o }
    }
    return $null
}

# 1. initialize
$id1 = Send-Req 'bridge/initialize' @{
    token = $inst.token
    protocolVersion = 1
    client = @{ name = 'DeskProbe'; version = '1.0'; kind = 'standalone' }
}
$r1 = Read-UntilId $id1
Write-Output ("initialize ok=" + ($null -ne $r1 -and $null -ne $r1.result))

# 2. list
$id2 = Send-Req 'conversation/list' @{ limit = 20 }
$r2 = Read-UntilId $id2
if ($null -eq $r2) { Write-Output "list 无响应"; exit }

$convs = $r2.result.conversations
Write-Output ("会话数=" + $convs.Count)
foreach ($c in $convs) { Write-Output ("  " + $c.conversationId + "  " + $c.title) }

# 3. attach 每一个，打印 state 里是否含 pendingQuestion
foreach ($c in $convs) {
    $id3 = Send-Req 'conversation/attach' @{ conversationId = $c.conversationId }
    $r3 = Read-UntilId $id3 -timeoutMs 20000
    if ($null -eq $r3) { Write-Output ("attach " + $c.conversationId + " 无响应"); continue }

    $st = $r3.result.snapshot.state
    if ($null -eq $st) { Write-Output ("[" + $c.title + "] 无 state"); continue }

    $keys = ($st.PSObject.Properties | ForEach-Object { $_.Name }) -join ','
    Write-Output ""
    Write-Output ("=== [" + $c.title + "] ===")
    Write-Output ("stateKeys: " + $keys)
    Write-Output ("activityState: " + $st.activityState)

    if ($st.PSObject.Properties.Name -contains 'pendingQuestion') {
        Write-Output "*** 有 pendingQuestion ***"
        $st.pendingQuestion | ConvertTo-Json -Depth 10
    } else {
        Write-Output "(没有 pendingQuestion)"
    }
    if ($st.PSObject.Properties.Name -contains 'pendingPermissions') {
        Write-Output ("pendingPermissions 数量: " + $st.pendingPermissions.Count)
    }
}

$writer.Dispose(); $reader.Dispose(); $pipe.Dispose()
