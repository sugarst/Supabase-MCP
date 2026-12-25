#requires -Version 7.4
# Browser-based PKCE. Login credentials and rotating tokens never enter process arguments.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Origin, [switch]$AutoDiscover)

$ErrorActionPreference='Stop'
if ($Origin -cnotmatch '^https://[a-zA-Z0-9.-]+(:[0-9]+)?$' -or ([uri]$Origin).Authority -ne $Origin.Substring(8)) {
    throw '请填写可信的 HTTPS 源站，不含路径、用户信息或末尾斜线。'
}
$node=(Get-Command node.exe -CommandType Application | Select-Object -First 1).Source
if ([int](& $node -p 'process.versions.node.split(".")[0]') -lt 24) { throw '需要 Node.js 24 或以上版本。' }
$VerbosePreference='SilentlyContinue'
$DebugPreference='SilentlyContinue'
$issuer = "$origin/realms/mcp-pilot"
$oidc = "$issuer/protocol/openid-connect"
$redirect = 'http://127.0.0.1:18763/callback'
$web = @{NoProxy=$true; MaximumRedirection=0; TimeoutSec=20; ErrorAction='Stop'}
function ConvertTo-McpBase64Url([byte[]]$Bytes) {
    [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+','-').Replace('/','_')
}
$resource = $null
if ($AutoDiscover) {
    $resource = "$origin/mcp"
    $metadata = & $node --use-system-ca (Join-Path $PSScriptRoot 'discover.mjs') $resource $issuer
    if ($LASTEXITCODE -ne 0) { throw '无法确认 MCP 自动发现配置，请核对入口和证书。' }
    $discovery = $metadata | ConvertFrom-Json
} else {
    $discovery = Invoke-RestMethod @web -Uri "$issuer/.well-known/openid-configuration"
}
if ($discovery.issuer -cne $issuer -or $discovery.authorization_endpoint -cne "$oidc/auth" -or
    $discovery.token_endpoint -cne "$oidc/token" -or (!$AutoDiscover -and 'S256' -cnotin $discovery.code_challenge_methods_supported)) {
    throw '身份提供方或登录端点不符合当前 MCP 配置。'
}
$state = ConvertTo-McpBase64Url ([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$verifier = ConvertTo-McpBase64Url ([Security.Cryptography.RandomNumberGenerator]::GetBytes(48))
$challenge = ConvertTo-McpBase64Url ([Security.Cryptography.SHA256]::HashData([Text.Encoding]::ASCII.GetBytes($verifier)))
$policyFile = Join-Path $PSScriptRoot '../../catalog/releases/phase2-readonly-v1/workbuddy.json'
$manifestFile = Join-Path (Split-Path -Parent $policyFile) 'manifest.json'
$manifest = Get-Content -LiteralPath $manifestFile -Raw | ConvertFrom-Json
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $policyFile).Hash -ne $manifest.sha256.'workbuddy.json') {
    throw '客户端清单与发布包摘要不匹配。'
}
$policy = Get-Content -LiteralPath $policyFile -Raw | ConvertFrom-Json
if ($policy.releaseId -cne 'phase2-readonly-v1' -or 'openid' -cnotin $policy.scopes) { throw '客户端发布清单无效。' }
$scope = $policy.scopes -join ' '
$query = [Web.HttpUtility]::ParseQueryString('')
$query['client_id']='desktop'
$query['redirect_uri']=$redirect
$query['response_type']='code'
$query['scope']=$scope
if ($AutoDiscover) {
    $query['resource']=$resource
    $query['scope']=$discovery.scope
}
$query['state']=$state
$query['code_challenge_method']='S256'
$query['code_challenge']=$challenge
$authorize = "$oidc/auth?" + $query.ToString()
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,18763)
$listener.ExclusiveAddressUse = $true
try {
    try { $listener.Start() } catch {
        throw '本机 18763 端口不可用。请先完成或关闭先前的登录窗口，再发起新登录。'
    }

    Write-Host '已监听 127.0.0.1:18763，请保持本窗口打开并完成浏览器登录。'
    Start-Process -FilePath $authorize
    $deadline = [DateTime]::UtcNow.AddMinutes(10)
    $code = $null
    while (-not $code) {
        if ([DateTime]::UtcNow -ge $deadline) { throw '等待浏览器回调超时，请重新运行。' }
        if (-not $listener.Pending()) { Start-Sleep -Milliseconds 100; continue }
        $client = $listener.AcceptTcpClient()
        try {
            $client.ReceiveTimeout = 3000
            $client.SendTimeout = 3000
            $stream = $client.GetStream()
            $reader = [IO.StreamReader]::new($stream,[Text.Encoding]::ASCII)
            $line = $reader.ReadLine()
            if ($line -cnotmatch '^GET /callback\?([^ ]+) HTTP/1\.[01]$') {continue}
            $params = [Web.HttpUtility]::ParseQueryString($Matches[1])
            if ($params['state'] -cne $state -or (($AutoDiscover -or $params['iss']) -and $params['iss'] -cne $issuer)) {
                $bad=[Text.Encoding]::UTF8.GetBytes("HTTP/1.1 400 Bad Request`r`nContent-Type: text/plain; charset=utf-8`r`nCache-Control: no-store`r`nConnection: close`r`n`r`n该登录链接已过期或与当前请求不匹配。请使用新窗口登录。")
                $stream.Write($bad,0,$bad.Length)
                continue
            }
            $hostOk = $false
            for ($i=0; $i -lt 64; $i++) {
                $header = $reader.ReadLine()
                if (-not $header) {break}
                if ($header -match '^Host:\s*127\.0\.0\.1:18763\s*$') {$hostOk=$true}
            }
            if (-not $hostOk) {continue}
            $code=$params['code']
            $reply="HTTP/1.1 200 OK`r`nContent-Type: text/plain; charset=utf-8`r`nCache-Control: no-store`r`nReferrer-Policy: no-referrer`r`nConnection: close`r`n`r`n请关闭此页面，返回 PowerShell 查看登录结果。"
            $bytes = [Text.Encoding]::UTF8.GetBytes($reply)
            $stream.Write($bytes,0,$bytes.Length)
            if ($params['error'] -ceq 'access_denied') {throw '已取消本次登录，未创建本地代理。'}
            if (-not $code -or $params.GetValues('code').Count -ne 1 -or $params['error']) {throw '登录未授权，请联系 mcp-pilot 身份域管理员。'}
        } catch [IO.IOException] {continue} finally { $client.Dispose() }
    }
} finally { $listener.Stop() }

$fields = @{grant_type='authorization_code';client_id='desktop';redirect_uri=$redirect;code=$code;code_verifier=$verifier}
if ($AutoDiscover) { $fields.resource=$resource }
try {
    $response = Invoke-RestMethod @web -Uri "$oidc/token" -Method Post -ContentType 'application/x-www-form-urlencoded' -Body $fields
} catch {throw 'Keycloak 换取访问令牌失败，请重新运行。'}
if (-not $response.access_token) {throw 'Keycloak 没有返回 access_token。'}
$token = ConvertTo-SecureString $response.access_token -AsPlainText -Force
Write-Host "已取得 Keycloak access_token，有效期 $($response.expires_in) 秒。"
$received=[DateTime]::UtcNow
# A second PKCE login in the same browser may share an existing Keycloak sid.
$probe=@{jsonrpc='2.0';id=1;method='initialize';params=@{protocolVersion='2025-06-18';capabilities=@{};clientInfo=@{name='workbuddy-login';version='1'}}}
$headers=@{Accept='application/json, text/event-stream'}
$init=Invoke-WebRequest @web -Uri "$origin/mcp" -Method Post -Authentication Bearer -Token $token -Headers $headers -ContentType 'application/json' -Body ($probe|ConvertTo-Json -Depth 6 -Compress) -SkipHttpErrorCheck
if ($init.StatusCode -eq 200 -and $init.Headers['Mcp-Session-Id']) {
    Write-Host '当前登录已有有效的 Supabase 会话，复用已有绑定。'
    $headers['Mcp-Session-Id']=$init.Headers['Mcp-Session-Id'][0]
    $headers['MCP-Protocol-Version']='2025-06-18'
    $null=Invoke-WebRequest @web -Uri "$origin/mcp" -Method Delete -Authentication Bearer -Token $token -Headers $headers -SkipHttpErrorCheck
} elseif ($init.StatusCode -eq 403 -and ($init.Headers['WWW-Authenticate'] -join ' ') -match 'insufficient_scope') {
    throw '该客户端授权范围不足，请核对预登记的权限后重新登录。'
} elseif ($init.StatusCode -eq 403) {
    $email = Read-Host "Supabase 邮箱（绑定到 $origin）"
    $password = Read-Host 'Supabase 密码' -AsSecureString
    try {
        $payload = @{email=$email;password=([PSCredential]::new($email,$password)).GetNetworkCredential().Password} | ConvertTo-Json -Compress
        $link = Invoke-WebRequest @web -Method Post -Uri "$origin/pilot/link" -Authentication Bearer -Token $token -ContentType 'application/json; charset=utf-8' -Body $payload -SkipHttpErrorCheck
    } catch {throw '绑定请求失败，请检查网络或证书。'}
    finally { $payload=$null; $password.Dispose() }
    if ($link.StatusCode -ne 204) {
        throw "Supabase 绑定失败，HTTP $($link.StatusCode)。403 请核对账号和权限，409 请核对已有绑定。没有执行解绑或覆盖。"
    }
} else { throw "无法验证 MCP 登录，HTTP $($init.StatusCode)。请重新登录。" }
if (!$response.refresh_token) {throw '未获得刷新令牌，请检查 desktop 客户端设置。'}
$relay=Join-Path $PSScriptRoot 'relay.mjs'
$proc=[Diagnostics.Process]::new()
$proc.StartInfo.FileName=$node
$proc.StartInfo.UseShellExecute=$false
$proc.StartInfo.RedirectStandardInput=$true
$proc.StartInfo.StandardInputEncoding=[Text.UTF8Encoding]::new($false)
$proc.StartInfo.ArgumentList.Add('--use-system-ca')
$proc.StartInfo.ArgumentList.Add($relay)
try {
    $null=$proc.Start()
    $proc.StandardInput.WriteLine((@{origin=$origin;resource=$resource;tokens=@{access_token=$response.access_token;refresh_token=$response.refresh_token;expires_in=([int]$response.expires_in-[int]([DateTime]::UtcNow-$received).TotalSeconds)}} | ConvertTo-Json -Compress))
    $proc.StandardInput.Close()
    $response=$null
    $proc.WaitForExit()
} finally {
    if ($proc.Id -and !$proc.HasExited) { $proc.Kill() }
    $proc.Dispose()
}
