#requires -Version 7.4
# Check the complete Git index, including staged content hidden by later worktree edits.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$images = @{
    'docs/images/settings.png'   = '820940E6936E8BE582C4BE1F53155B3C5C0019E80E7946E25D8F82A2E1A0AAD8'
    'docs/images/dictionary.png' = '30420A4BC88079AC88BAF25C642DA75CF8C71E4F18F0E29922055BC4CAC2BD20'
    'docs/images/models.png'     = 'D07CA55F4211285E0A125EB1B8957715D317880A3E71B80962D6732BDA1F43AA'
}
$paths = @(
    '.gitignore', '.gitattributes', '.githooks/pre-commit', 'README.md', 'start.ps1', 'build-exe.ps1',
    'config/appsettings.example.json', 'docs/configuration.md',
    'scripts/check-public.ps1', 'scripts/import-legacy.ps1', 'scripts/local_asr_server.py',
    'scripts/qwen3_asr_transcribe.py'
)
$blocks = @{
    'API token' = '(?i)(?:sk-|ghp_|github_pat_|AIza|AKIA)[a-z0-9_-]{16,}|bearer\s+[a-z0-9_/+.-]{12,}|dpapi:[a-z0-9+/=]{8,}'
    'private key' = '-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----'
    'local path' = '(?i)\b[a-z]:[\\/]+(?:users|documents and settings|program files)[\\/]'
    'network address' = '(?<![\d.])(?:10\.\d+|192\.168|172\.(?:1[6-9]|2\d|3[01]))\.\d+\.\d+(?![\d.])'
    'inline credential' = '(?i)\b(?:ApiKey|password|access_token|client_secret)["'']?\s*[:=]\s*["''](?!env:)[^"''\s]{8,}["'']'
}
function Confirm-Example([string]$text) {
    try { $config = [Text.Json.Nodes.JsonNode]::Parse($text) }
    catch { throw 'Invalid public configuration JSON.' }
    if ($config['SchemaVersion'].ToString() -ne '1' -or
        $config['Injection']['ContextRules'].Count -ne 0 -or $config['Injection']['WordReplacements'].Count -ne 0 -or
        $config['ContextCache']['Enabled'].GetValue[bool]() -or $config['ContextCache']['SaveRawTranscript'].GetValue[bool]() -or
        $config['AsrHotwords']['AutoLearn'].GetValue[bool]() -or $config['AutoPolish']['Enabled'].GetValue[bool]()) {
        throw 'Public defaults must contain no corrections, history, automatic learning or automatic polishing.'
    }
    $pending = [Collections.Generic.Stack[Text.Json.Nodes.JsonNode]]::new()
    $pending.Push($config)
    while ($pending.Count) {
        $node = $pending.Pop()
        if ($node -is [Text.Json.Nodes.JsonObject]) {
            foreach ($item in $node.GetEnumerator()) {
                if ($item.Key -eq 'ApiKey' -and $item.Value.ToString() -cnotmatch '^env:[A-Za-z_][A-Za-z0-9_]*$') {
                    throw 'The public configuration may only reference environment variable names.'
                }
                if ($item.Key -in 'SystemPrompt','SpeechGistPrompt','ClipboardExplainPrompt','IncludeRecentContext','SendPromptCacheKey' -and
                    $item.Value.ToString() -cne 'false') { throw 'Do not publish personal prompts or enable model context sharing.' }
                $pending.Push($item.Value)
            }
        } elseif ($node -is [Text.Json.Nodes.JsonArray]) {
            foreach ($item in $node) { $pending.Push($item) }
        }
    }
}
$entries = @(git -C $root -c core.quotepath=true ls-files --stage)
if ($LASTEXITCODE -ne 0 -or !$entries.Count) { throw 'Cannot read a nonempty Git index.' }
$start = [Diagnostics.ProcessStartInfo]::new('git')
$start.UseShellExecute = $false
$start.WorkingDirectory = $root
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.CreateNoWindow = $true
$start.ArgumentList.Add('cat-file')
$start.ArgumentList.Add('--batch')
$process = [Diagnostics.Process]::Start($start)
$stream = $process.StandardOutput.BaseStream
$utf8 = [Text.UTF8Encoding]::new($false, $true)
try {
    foreach ($entry in $entries) {
        if ($entry -cnotmatch '^(100644|100755) ([a-f0-9]{40,64}) 0\t([a-zA-Z0-9._/-]+)$') {
            throw 'Unexpected path, link, submodule or merge conflict in the index.'
        }
        $oid = $Matches[2]
        $path = $Matches[3]
        if ($path -cmatch '^docs/images/[a-z]+\.png$' -and $images.ContainsKey($path)) {
            $image = $true
        } else {
            $image = $false
            if ($path -cnotin $paths -and
                $path -cnotmatch '^src/AiInput\.Windows/(?:[A-Za-z][A-Za-z0-9]*/)?[A-Za-z0-9.]+\.(?:cs|csproj|xaml|manifest)$' -and
                $path -cnotmatch '^tests/AiInput\.ConnectionTests/[A-Za-z0-9.]+\.(?:cs|csproj)$') {
                throw "File outside the public source list: $path"
            }
            if ($path -match '(^|/)(private|bin|obj|cache|logs|backups|recordings|dist)/|\.(local|secrets|bak)\.') {
                throw "Private or generated file: $path"
            }
        }
        $process.StandardInput.WriteLine($oid)
        $process.StandardInput.Flush()
        $header = ''
        while (($b = $stream.ReadByte()) -ne 10) {
            if ($b -lt 0 -or $header.Length -gt 128) { throw 'Bad git cat-file response.' }
            $header += [char]$b
        }
        if ($header -cnotmatch "^$oid blob ([0-9]+)$" -or [long]$Matches[1] -gt 1048576) {
            throw "Unexpected or oversized Git blob: $path"
        }
        $bytes = [byte[]]::new([int]$Matches[1])
        $stream.ReadExactly($bytes, 0, $bytes.Length)
        if ($stream.ReadByte() -ne 10) { throw 'Incomplete Git blob.' }
        if ($image) {
            $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
            if ($hash -cne $images[$path]) { throw "Review this screenshot for personal information and update its hash: $path" }
            continue
        }
        $text = $utf8.GetString($bytes)
        if ($text.Contains([char]0)) { throw "Unexpected binary data: $path" }
        foreach ($rule in $blocks.GetEnumerator()) {
            if ($text -match $rule.Value) { throw "Possible $($rule.Key) in $path" }
        }
        if ($path -ceq 'config/appsettings.example.json') { Confirm-Example $text }
    }
} finally {
    $process.StandardInput.Close()
    $process.WaitForExit()
    $exit = $process.ExitCode
    $process.Dispose()
}
if ($exit) { throw 'Git failed to read staged content.' }
Write-Output "Public index checked: $($entries.Count) files."
