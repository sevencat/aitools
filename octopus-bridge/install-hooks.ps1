<#
.SYNOPSIS
    把 CodeBuddy 的 hooks 指向 octopus-bridge/cb-signal.mjs。

.DESCRIPTION
    与 Octopus 给 Claude Code 生成的 hooks 是同一个思路：hook 里只调用转发器，
    真正的数据由转发器包成 Octopus 的信封发给 SignalHub。
    CodeBuddy 没有临时加 hooks 的命令行开关，所以直接写 settings.json：
      项目级 <Target>/.codebuddy/settings.json
      用户级 -User（~/.codebuddy/settings.json）
    重复执行不会叠加，-Remove 只删掉本工具的条目。

.EXAMPLE
    .\install-hooks.ps1 -Target . 
    .\install-hooks.ps1 -Target . -Remove
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string]$Target,

    [string]$SignalScript = '',

    [switch]$Remove
)

$ErrorActionPreference = 'Stop'

try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

if (-not $SignalScript) {
    $SignalScript = Join-Path $PSScriptRoot 'cb-signal.mjs'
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

$settings = @{}

if (Test-Path -LiteralPath $settingsFile) {
    $raw = Get-Content -LiteralPath $settingsFile -Raw -Encoding UTF8
    if ($raw -and $raw.Trim()) {
        $existing = ConvertTo-Hashtable ($raw | ConvertFrom-Json)
        if ($existing -isnot [hashtable]) {
            throw "无法解析 $settingsFile"
        }
        if ($raw -notmatch 'cb-signal\.mjs') {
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
    return [bool]($commands -match 'cb-signal\.mjs')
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

    [System.IO.File]::WriteAllText($settingsFile, ($settings | ConvertTo-Json -Depth 20), $utf8NoBom)
    Write-Host "已从 $targetPath 移除 cb-signal hooks。" -ForegroundColor Green
    return
}

$scriptPath = (Resolve-Path -LiteralPath $SignalScript).Path -replace '\\', '/'
$node = 'node'

function HookCommand {
    param([string]$Channel)

    return '{0} "{1}" hook --agent codebuddy --channel {2}' -f $node, $scriptPath, $Channel
}

# 通道名必须与 codebuddy.agent.json 的 signals.channels 完全一致，否则 hub 会按未声明通道丢弃。
$groups = @{
    SessionStart     = @(@{ matcher = 'startup'; hooks = @(@{ type = 'command'; command = (HookCommand 'session-start'); timeout = 10 }) })
    UserPromptSubmit = @(@{ hooks = @(@{ type = 'command'; command = (HookCommand 'prompt-submit'); timeout = 10 }) })
    PreToolUse       = @(@{ matcher = '*'; hooks = @(@{ type = 'command'; command = (HookCommand 'pre-tool'); timeout = 10 }) })
    PostToolUse      = @(@{ matcher = '*'; hooks = @(@{ type = 'command'; command = (HookCommand 'post-tool'); timeout = 10 }) })
    Stop             = @(@{ hooks = @(@{ type = 'command'; command = (HookCommand 'stop'); timeout = 10 }) })
    SessionEnd       = @(@{ matcher = '*'; hooks = @(@{ type = 'command'; command = (HookCommand 'session-end'); timeout = 10 }) })
    PreCompact       = @(@{ matcher = '*'; hooks = @(@{ type = 'command'; command = (HookCommand 'compact'); timeout = 10 }) })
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

[System.IO.File]::WriteAllText($settingsFile, ($settings | ConvertTo-Json -Depth 20), $utf8NoBom)

Write-Host ""
Write-Host "已为 $targetPath 写入 cb-signal hooks。" -ForegroundColor Green
Write-Host "  转发器：$scriptPath"
Write-Host "  配置：  $settingsFile"
Write-Host ""
Write-Host "端点与令牌运行时从环境变量读取（OCTOPUS_SIGNAL_ENDPOINT / OCTOPUS_SIGNAL_TOKEN），" -ForegroundColor Yellow
Write-Host "没有的话回退到 ~/.octopus-signal/state.json（signal-hub.mjs 启动时会写）。" -ForegroundColor Yellow
