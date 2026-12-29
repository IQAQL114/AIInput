#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SourceRoot,
    [string]$AppHome = (Split-Path -Parent $PSScriptRoot)
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw '请在目标 Windows 账户下运行迁移。' }
$source = (Get-Item -LiteralPath $SourceRoot).FullName
$destination = (Get-Item -LiteralPath $AppHome).FullName
$private = Join-Path $destination 'private'
if (Test-Path -LiteralPath $private) { throw '目标已有 private 目录。为保护已有设置，迁移已停止。' }
$inputFile = Join-Path $source 'config\appsettings.json'
$wordFile = Join-Path $source 'hotwords.json'
function Read-LegacyFile([string]$Path) {
    $file = Get-Item -LiteralPath $Path
    if ($file.LinkType -or $file.PSIsContainer) { throw '迁移只接受普通文件。' }
    $text = [IO.File]::ReadAllText($file.FullName, [Text.Encoding]::UTF8)
    try { return ,([Text.Json.Nodes.JsonNode]::Parse($text)) }
    catch { throw '无法解析旧版 JSON，请检查文件格式。' }
}
function Protect-ApiKeys([Text.Json.Nodes.JsonNode]$Node) {
    if ($Node -is [Text.Json.Nodes.JsonObject]) {
        $names = @($Node.GetEnumerator() | ForEach-Object { $_.Key })
        foreach ($name in $names) {
            if ($name -ceq 'ApiKey') {
                $plain = $Node[$name].GetValue[string]()
                if (!$plain -or $plain -cmatch '^env:[A-Za-z_][A-Za-z0-9_]*$') { continue }
                if ($plain.StartsWith('dpapi:')) { throw '输入文件已经含有受保护的凭据，不能按旧版迁移。' }
                $bytes = [Text.Encoding]::UTF8.GetBytes($plain)
                try {
                    $cipher = [Security.Cryptography.ProtectedData]::Protect(
                        $bytes, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
                    $verify = [Security.Cryptography.ProtectedData]::Unprotect(
                        $cipher, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
                    try {
                        if (![Security.Cryptography.CryptographicOperations]::FixedTimeEquals($bytes, $verify)) {
                            throw '无法验证凭据。'
                        }
                    } finally { [Array]::Clear($verify, 0, $verify.Length) }
                    $Node[$name] = [Text.Json.Nodes.JsonValue]::Create('dpapi:' + [Convert]::ToBase64String($cipher))
                } finally { [Array]::Clear($bytes, 0, $bytes.Length) }
            } elseif ($null -ne $Node[$name]) {
                Protect-ApiKeys $Node[$name]
            }
        }
    } elseif ($Node -is [Text.Json.Nodes.JsonArray]) {
        foreach ($item in $Node) { if ($null -ne $item) { Protect-ApiKeys $item } }
    }
}
$settings = Read-LegacyFile $inputFile
if ($settings -isnot [Text.Json.Nodes.JsonObject] -or $settings.ContainsKey('SchemaVersion') -or
    $settings['SpeechProfiles'].Count -lt 1 -or $settings['PolishProfiles'].Count -lt 1) {
    throw '仅支持包含 SpeechProfiles 和 PolishProfiles 的旧版配置。'
}
Protect-ApiKeys $settings
$settings['SchemaVersion'] = [Text.Json.Nodes.JsonValue]::Create([int]1)
foreach ($entry in $settings['PolishProfiles'].GetEnumerator()) {
    $profile = $entry.Value
    foreach ($key in 'IncludeRecentContext','SendPromptCacheKey') {
        if (!$profile.ContainsKey($key)) { $profile[$key] = [Text.Json.Nodes.JsonValue]::Create($true) }
    }
}
if (!$settings.ContainsKey('ContextCache')) {
    $settings['ContextCache'] = [Text.Json.Nodes.JsonObject]::new()
}
foreach ($key in 'Enabled','SaveRawTranscript') {
    if (!$settings['ContextCache'].ContainsKey($key)) {
        $settings['ContextCache'][$key] = [Text.Json.Nodes.JsonValue]::Create($true)
    }
}
if ($settings['ContextCache']) {
    $settings['ContextCache']['FilePath'] = [Text.Json.Nodes.JsonValue]::Create('%AI_INPUT_HOME%\private\cache\context-cache.jsonl')
}
if ($settings['Audio'] -and $settings['Audio']['InboxDirectory'] -and
    $settings['Audio']['InboxDirectory'].ToString() -eq '%AI_INPUT_HOME%\cache\inbox') {
    $settings['Audio']['InboxDirectory'] = [Text.Json.Nodes.JsonValue]::Create('%AI_INPUT_HOME%\private\cache\inbox')
}
if (Test-Path -LiteralPath $wordFile) { $words = Read-LegacyFile $wordFile } else {
    $words = [Text.Json.Nodes.JsonNode]::Parse('{"version":1,"context":"","words":[]}')
}
if ($words -isnot [Text.Json.Nodes.JsonObject] -or $words['words'] -isnot [Text.Json.Nodes.JsonArray] -or
    $words['version'].ToString() -ne '1') { throw '热词文件必须为带有 words 数组的版本 1 词表。' }
$jsonOptions = [Text.Json.JsonSerializerOptions]::new([Text.Json.JsonSerializerOptions]::Default)
$jsonOptions.WriteIndented = $true
$jsonOptions.Encoder = [Text.Encodings.Web.JavaScriptEncoder]::UnsafeRelaxedJsonEscaping
$settingsText = $settings.ToJsonString($jsonOptions)
$wordsText = $words.ToJsonString($jsonOptions)
$stage = Join-Path $destination ('.import-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($stage)
try {
    [IO.File]::WriteAllText((Join-Path $stage 'settings.json'), $settingsText, [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllText((Join-Path $stage 'hotwords.json'), $wordsText, [Text.UTF8Encoding]::new($false))
    [IO.Directory]::Move($stage, $private)
} finally {
    if (Test-Path -LiteralPath $stage) {
        foreach ($fileName in 'settings.json','hotwords.json') {
            $file = Join-Path $stage $fileName
            if (Test-Path -LiteralPath $file -PathType Leaf) { Remove-Item -LiteralPath $file }
        }
        [IO.Directory]::Delete($stage, $false)
    }
}
Write-Output "已导入 $($settings['SpeechProfiles'].Count) 个识别模型、$($settings['PolishProfiles'].Count) 个文字模型和 $($words['words'].Count) 个热词。旧文件未更改。"
