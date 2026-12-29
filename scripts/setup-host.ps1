param(
    [ValidateSet('arm64', 'x64')]
    [string]$Mode = 'arm64',
    [int]$Port = 8787,
    [string]$StatePath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($Mode -eq 'arm64') {
    . (Join-Path $PSScriptRoot 'arm64-common.ps1')
    if (-not $StatePath) { $StatePath = Join-Path $script:ProjectRoot '.state\integrated' }
} else {
    . (Join-Path $PSScriptRoot 'x64-common.ps1')
}

$listener = [System.Net.HttpListener]::new()
$prefix = "http://127.0.0.1:$Port/"
$listener.Prefixes.Add($prefix)
$listener.Start()

$uiRoot = Join-Path $PSScriptRoot 'setup-ui'
$shutdown = $false

function Send-JsonResponse([System.Net.HttpListenerResponse]$Response, $Payload, [int]$StatusCode = 200) {
    $json = $Payload | ConvertTo-Json -Depth 8
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($json)
    $Response.StatusCode = $StatusCode
    $Response.ContentType = 'application/json; charset=utf-8'
    $Response.ContentLength64 = $bytes.Length
    $Response.OutputStream.Write($bytes, 0, $bytes.Length)
    $Response.Close()
}

function Send-FileResponse([System.Net.HttpListenerResponse]$Response, [string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        Send-JsonResponse $Response @{ error = 'Not Found' } 404
        return
    }
    $extension = [IO.Path]::GetExtension($Path).ToLowerInvariant()
    $contentType = switch ($extension) {
        '.html' { 'text/html; charset=utf-8' }
        '.js' { 'application/javascript; charset=utf-8' }
        '.css' { 'text/css; charset=utf-8' }
        default { 'application/octet-stream' }
    }
    $bytes = [IO.File]::ReadAllBytes($Path)
    $Response.StatusCode = 200
    $Response.ContentType = $contentType
    $Response.ContentLength64 = $bytes.Length
    $Response.OutputStream.Write($bytes, 0, $bytes.Length)
    $Response.Close()
}

function Read-BodyJson([System.Net.HttpListenerRequest]$Request) {
    $reader = [IO.StreamReader]::new($Request.InputStream, $Request.ContentEncoding)
    try { $content = $reader.ReadToEnd() } finally { $reader.Dispose() }
    if ([string]::IsNullOrWhiteSpace($content)) { return @{} }
    return $content | ConvertFrom-Json
}

Write-Host "LegacyAI setup UI available at $prefix"
Write-Host 'Open this URL to run preflight checks and launch the companion service.'
Start-Process -FilePath $prefix -ErrorAction Stop

try {
    while (-not $shutdown) {
        $context = $listener.GetContext()
        $request = $context.Request
        $response = $context.Response
        $path = $request.Url.AbsolutePath
        try {
            if ($request.HttpMethod -eq 'GET' -and ($path -eq '/' -or $path -eq '/index.html')) {
                Send-FileResponse $response (Join-Path $uiRoot 'index.html')
                continue
            }
            if ($request.HttpMethod -eq 'GET' -and $path -eq '/app.js') {
                Send-FileResponse $response (Join-Path $uiRoot 'app.js')
                continue
            }
            if ($request.HttpMethod -eq 'GET' -and $path -eq '/style.css') {
                Send-FileResponse $response (Join-Path $uiRoot 'style.css')
                continue
            }
            if ($request.HttpMethod -eq 'POST' -and $path -eq '/api/preflight') {
                $json = & (Join-Path $PSScriptRoot 'preflight.ps1') -Mode $Mode -Output json
                $code = $LASTEXITCODE
                $report = $json | ConvertFrom-Json
                Send-JsonResponse $response @{
                    exitCode = $code
                    report   = $report
                }
                continue
            }
            if ($request.HttpMethod -eq 'POST' -and $path -eq '/api/start') {
                $preflightJson = & (Join-Path $PSScriptRoot 'preflight.ps1') -Mode $Mode -Output json
                $preflightCode = $LASTEXITCODE
                $preflight = $preflightJson | ConvertFrom-Json
                if ($preflightCode -eq 2 -or $preflight.overallStatus -eq 'fail') {
                    throw 'Preflight checks are failing. Run checks and resolve blockers before start.'
                }
                if ($preflightCode -ne 0) { throw 'Preflight checks could not complete before start.' }
                if ($Mode -eq 'arm64') {
                    $name = 'legacyai-integrated'
                    $existing = & docker ps -a --filter "name=^/$name`$" --format '{{.Names}}'
                    Assert-NativeSuccess 'Checking existing integrated lifecycle'
                    $running = $false
                    if ($existing) {
                        Assert-OwnedIntegratedContainer $name
                        $running = (& docker inspect $name --format '{{.State.Running}}') -eq 'true'
                        Assert-NativeSuccess 'Checking existing integrated lifecycle state'
                    }
                    if (-not $running) {
                        & (Join-Path $PSScriptRoot 'start-integrated.ps1') -ContainerName $name -StatePath $StatePath
                        if ($LASTEXITCODE -ne 0) { throw 'Failed to start integrated lifecycle.' }
                    }
                    $origin = Wait-IntegratedReady $name $StatePath
                    Send-JsonResponse $response @{
                        started      = $true
                        companionUrl = "$origin/companion/index.html"
                        origin       = $origin
                    }
                    $shutdown = $true
                } else {
                    $payload = Read-BodyJson $request
                    if (-not $payload.StatePath -or -not $payload.PublishedPath) {
                        throw 'x64 start requires StatePath and PublishedPath.'
                    }
                    $args = @{
                        StatePath     = [string]$payload.StatePath
                        PublishedPath = [string]$payload.PublishedPath
                    }
                    if ($payload.SourceDatabase) { $args.SourceDatabase = [string]$payload.SourceDatabase }
                    if ($payload.AdminKey) { $args.AdminKey = [string]$payload.AdminKey }
                    & (Join-Path $PSScriptRoot 'start.ps1') @args
                    if ($LASTEXITCODE -ne 0) { throw 'Failed to start x64 lifecycle.' }
                    $port = if ($payload.Port) { [int]$payload.Port } else { 8080 }
                    Send-JsonResponse $response @{
                        started      = $true
                        companionUrl = "http://127.0.0.1:$port"
                        origin       = "http://127.0.0.1:$port"
                    }
                    $shutdown = $true
                }
                continue
            }
            Send-JsonResponse $response @{ error = 'Not Found' } 404
        } catch {
            Send-JsonResponse $response @{
                error = $_.Exception.Message
            } 500
        }
    }
}
finally {
    if ($listener.IsListening) { $listener.Stop() }
    $listener.Close()
}
