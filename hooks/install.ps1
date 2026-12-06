[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string]$Target,

    [string]$ServerUrl = 'http://127.0.0.1:5170',

    [string]$TokenFile = '',

    [switch]$Remove
)

$ErrorActionPreference = 'Stop'

# Windows PowerShell 5.1 的控制台默认是 ANSI，先切到 UTF-8，中文提示才不会乱码。
try {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
}
catch {
    # 某些宿主（如 ISE）不允许改，忽略即可。
}

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

function Save-Json {
    param([hashtable]$Value, [string]$Path)

    # 必须无 BOM：CodeBuddy 用 Node 读取 settings.json，BOM 会导致 JSON 解析失败。
    $json = $Value | ConvertTo-Json -Depth 20
    [System.IO.File]::WriteAllText($Path, $json, $utf8NoBom)
}

$repoRoot = Split-Path -Parent $PSScriptRoot

# PS 5.1 的 ConvertFrom-Json 没有 -AsHashtable，这里统一转成哈希表，5.1 / 7 都能用。
function ConvertTo-Hashtable {
    param($Value)

    if ($Value -is [System.Management.Automation.PSCustomObject]) {
        $hash = @{}
        foreach ($property in $Value.PSObject.Properties) {
            $hash[$property.Name] = ConvertTo-Hashtable $property.Value
        }
        return $hash
    }

    if ($Value -is [System.Collections.IEnumerable] -and $Value -isnot [string]) {
        $items = @()
        foreach ($item in $Value) {
            $items += , (ConvertTo-Hashtable $item)
        }
        return , $items
    }

    return $Value
}

$hookScript = Join-Path $PSScriptRoot 'cb-hook.mjs'

if (-not (Test-Path -LiteralPath $hookScript)) {
    throw "找不到 hook 脚本：$hookScript"
}

if (-not (Test-Path -LiteralPath $Target)) {
    throw "目标目录不存在：$Target"
}

$targetPath = (Resolve-Path -LiteralPath $Target).Path
$settingsDir = Join-Path $targetPath '.codebuddy'
$settingsFile = Join-Path $settingsDir 'settings.json'

if (-not (Test-Path -LiteralPath $settingsDir)) {
    New-Item -ItemType Directory -Path $settingsDir | Out-Null
}

$settings = @{}

if (Test-Path -LiteralPath $settingsFile) {
    $raw = Get-Content -LiteralPath $settingsFile -Raw -Encoding UTF8
    if ($raw -and $raw.Trim()) {
        $existing = ConvertTo-Hashtable ($raw | ConvertFrom-Json)
        if ($existing -isnot [hashtable]) {
            throw "无法解析 $settingsFile，请手动配置 hooks。"
        }

        # 只在首次改写别人的配置时留备份，重复安装不产生一堆 .bak。
        if ($raw -notmatch 'cb-hook\.mjs') {
            $backup = "$settingsFile.bak-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
            Copy-Item -LiteralPath $settingsFile -Destination $backup
            Write-Host "已备份原配置：$backup"
        }

        $settings = $existing
    }
}

function Test-IsOurs {
    param($Group)

    $commands = @($Group.hooks) | ForEach-Object { $_.command }
    return [bool]($commands -match 'cb-hook\.mjs')
}

if ($Remove) {
    if ($settings.ContainsKey('hooks')) {
        foreach ($eventName in @($settings['hooks'].Keys)) {
            $groups = @($settings['hooks'][$eventName])
            $kept = @($groups | Where-Object { -not (Test-IsOurs $_) })

            if ($kept.Count -gt 0) {
                $settings['hooks'][$eventName] = $kept
            }
            else {
                $settings['hooks'].Remove($eventName)
            }
        }

        if ($settings['hooks'].Count -eq 0) {
            $settings.Remove('hooks')
        }
    }

    Save-Json -Value $settings -Path $settingsFile
    Write-Host "已从 $targetPath 移除 CB Remote Desk hooks。" -ForegroundColor Green
    return
}

$command = 'node "' + ($hookScript -replace '\\', '/') + '"'

$groups = @{
    SessionStart     = @(@{ matcher = 'startup'; hooks = @(@{ type = 'command'; command = $command; timeout = 20 }) })
    PreToolUse       = @(@{ matcher = '*'; hooks = @(@{ type = 'command'; command = $command; timeout = 200 }) })
    PostToolUse      = @(@{ matcher = '*'; hooks = @(@{ type = 'command'; command = $command; timeout = 30 }) })
    UserPromptSubmit = @(@{ hooks = @(@{ type = 'command'; command = $command; timeout = 20 }) })
    Stop             = @(@{ hooks = @(@{ type = 'command'; command = $command; timeout = 20 }) })
    SessionEnd       = @(@{ matcher = '*'; hooks = @(@{ type = 'command'; command = $command; timeout = 20 }) })
    PreCompact       = @(@{ matcher = '*'; hooks = @(@{ type = 'command'; command = $command; timeout = 20 }) })
}

if (-not $settings.ContainsKey('hooks') -or $settings['hooks'] -isnot [hashtable]) {
    $settings['hooks'] = @{}
}

foreach ($eventName in $groups.Keys) {
    if (-not $settings['hooks'].ContainsKey($eventName)) {
        $settings['hooks'][$eventName] = @()
    }

    $existingGroups = @($settings['hooks'][$eventName])
    $kept = @($existingGroups | Where-Object { -not (Test-IsOurs $_) })
    $settings['hooks'][$eventName] = @($kept + $groups[$eventName])
}

$localDir = Join-Path $targetPath '.cb-remote'
New-Item -ItemType Directory -Path $localDir -Force | Out-Null
Set-Content -LiteralPath (Join-Path $localDir 'url') -Value $ServerUrl -NoNewline -Encoding ascii

$token = ''
if ($TokenFile) {
    if (-not (Test-Path -LiteralPath $TokenFile)) {
        throw "令牌文件不存在：$TokenFile"
    }
    $token = (Get-Content -LiteralPath $TokenFile -Raw).Trim()
}
else {
    # 服务端默认把数据放在 ~/.cb-remote/data；旧版本放在仓库 data/。
    $candidates = @(
        (Join-Path $env:USERPROFILE '.cb-remote/data/token.txt'),
        (Join-Path $env:USERPROFILE '.cb-remote/token'),
        (Join-Path $repoRoot 'data/token.txt')
    )

    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) {
            $token = (Get-Content -LiteralPath $candidate -Raw).Trim()
            if ($token) { break }
        }
    }
}

if ($token) {
    Set-Content -LiteralPath (Join-Path $localDir 'token') -Value $token -NoNewline -Encoding ascii
}
else {
    Write-Warning "未找到令牌。请先启动一次服务端（令牌会写入 ~/.cb-remote/data/token.txt），或稍后手动写入 $(Join-Path $localDir 'token')。"
}

Save-Json -Value $settings -Path $settingsFile

Write-Host ""
Write-Host "已为 $targetPath 安装 CB Remote Desk hooks。" -ForegroundColor Green
Write-Host "  hook 脚本：$hookScript"
Write-Host "  服务地址：$ServerUrl"
Write-Host "  令牌文件：$(Join-Path $localDir 'token')"
Write-Host "  配置文件：$settingsFile"
Write-Host ""
Write-Host "提示：.cb-remote/ 内含令牌，建议加入目标项目的 .gitignore；重启 CodeBuddy 后生效。" -ForegroundColor Yellow
Write-Host "移除：.\hooks\install.ps1 -Target <项目路径> -Remove" -ForegroundColor DarkGray
