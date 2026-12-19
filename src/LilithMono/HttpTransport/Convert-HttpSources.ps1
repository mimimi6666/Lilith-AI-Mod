# Runs on the flat Unity build projection only. Preserve the admission and
# address comparison code in the original callbacks.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$SourceRoot)

$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false)
$sourceDir = (Resolve-Path -LiteralPath $SourceRoot).ProviderPath
if (!(Test-Path -LiteralPath (Join-Path $sourceDir 'UnifiedProviderConnectedAddressTransport.cs')) -or
    !(Test-Path -LiteralPath (Join-Path $sourceDir 'Plugin.cs'))) {
    throw 'Expected the generated Mono source directory.'
}
function Update-ProjectedHttpFile([string]$name,[scriptblock]$convert) {
    $path = Join-Path $sourceDir $name
    $source = [IO.File]::ReadAllText($path)
    $result = & $convert $source
    if ($result -ceq $source) {throw "HTTP conversion did not match $name."}
    [IO.File]::WriteAllText($path,$result,$utf8)
}

foreach ($file in 'UnifiedProviderConnectedAddressTransport.cs','ProviderNeutralOneShotExecutor.cs','D045LocalTaskHarness.cs','D045CodexCapabilityHarness.cs') {
    Update-ProjectedHttpFile $file {
        param($s)
        $s = $s.Replace('SocketsHttpHandler','LilithMono.Http.PinnedHttpHandler')
        $s = $s.Replace('await socket.ConnectAsync(', 'await LilithMono.Http.PinnedSocket.ConnectAsync(socket, ')
        if ($file -eq 'UnifiedProviderConnectedAddressTransport.cs') {
            $s = $s.Replace('SocketsHttpConnectionContext','LilithMono.Http.PinnedConnectionContext')
            $s = $s -creplace 'private static readonly HttpRequestOptionsKey<UnifiedProviderConnectedAddressPlan>\s+RequestPlanKey = new\("Lilith\.D033\.ConnectedAddressPlan\.v1"\);','private const string RequestPlanKey = "Lilith.D033.ConnectedAddressPlan.v1";'
            $s = $s.Replace('request.Options.Set(RequestPlanKey, plan);', 'request.Properties.Add(RequestPlanKey, plan);')
            $binding = @'
connection.InitialRequestMessage.Properties.TryGetValue(RequestPlanKey, out var value)
            || value is not UnifiedProviderConnectedAddressPlan plan
            || connection.InitialRequestMessage.RequestUri == null
            || !SameAuthority(connection.InitialRequestMessage.RequestUri, plan.Context.Endpoint)
            || (plan.Context.Endpoint.Scheme == Uri.UriSchemeHttp
                && plan.Context.RouteScope != UnifiedProviderConnectedAddressRouteScope.LoopbackOnly)
'@
            $s = $s -creplace 'connection\.InitialRequestMessage\.Options\.TryGetValue\(\s+RequestPlanKey,\s+out var plan\)\s+\|\| plan == null', $binding
            if (!$s.Contains($binding)) { throw 'Missing Mono request plan binding.' }
        }
        if ($file -eq 'D045LocalTaskHarness.cs') {
            # Only advertise codecs available in the shipped Mono profile.
            $s = $s.Replace('DecompressionMethods.All', 'DecompressionMethods.GZip')
            $s = $s.Replace('CreatePinnedHttpClient(target);','CreatePinnedHttpClient(target, cancellation.Token);')
            $s = $s.Replace('CreatePinnedHttpClient(D045PinnedHttpsTarget target)', 'CreatePinnedHttpClient(D045PinnedHttpsTarget target, CancellationToken bodyDeadline)')
            $s = $s.Replace('new LilithMono.Http.PinnedHttpHandler', 'new LilithMono.Http.PinnedHttpHandler(bodyDeadline, target.Uri, MaximumUploadBytes)')
            # Upload verification only checks status. Do not buffer an unrestricted response.
            $s = $s.Replace('using var response = client.PostAsync(target.Uri, content, cancellation.Token)', 'using var upload = new HttpRequestMessage(HttpMethod.Post, target.Uri) { Content = content };
        using var response = client.SendAsync(upload, HttpCompletionOption.ResponseHeadersRead, cancellation.Token)')
            if (!$s.Contains('PinnedHttpHandler(bodyDeadline, target.Uri, MaximumUploadBytes)') -or !$s.Contains('client.SendAsync(upload,')) {
                throw 'Missing bounded Mono HTTPS upload conversion.'
            }
        }
        if ($file -eq 'D045CodexCapabilityHarness.cs') {
            $s = $s.Replace('new LilithMono.Http.PinnedHttpHandler','new LilithMono.Http.PinnedHttpHandler(cancellationToken, uri)')
            if (!$s.Contains('PinnedHttpHandler(cancellationToken, uri)')) {throw 'Missing public HTTPS target.'}
        }
        $s
    }
}
Update-ProjectedHttpFile 'Plugin.cs' {
    param($s)
    $s.Replace('throw new HttpRequestException($"TTS HTTP ', 'throw new LilithMono.Http.StatusException($"TTS HTTP ')
}
Update-ProjectedHttpFile 'LocalVoiceRetryPolicy.cs' {
    param($s)
    $s = $s.Replace('exception.StatusCode.HasValue','exception is LilithMono.Http.StatusException')
    $s = $s.Replace('if (exception is LilithMono.Http.StatusException)','if (exception is LilithMono.Http.StatusException response)')
    $s.Replace('exception.StatusCode.Value switch','response.StatusCode switch')
}
