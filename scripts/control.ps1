param([string]$ProfilePath = (Join-Path $env:LOCALAPPDATA 'AnytxtPlus'), [ValidateSet('status', 'settings', 'scan', 'pause', 'stop', 'search', 'preview', 'save')][string]$Method = 'status', [string]$Json = '')
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($ProfilePath)
$hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($root.ToUpperInvariant()))).Substring(0, 24)
$pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "AnytxtPlus-$hash", [IO.Pipes.PipeDirection]::InOut, [IO.Pipes.PipeOptions]::Asynchronous -bor [IO.Pipes.PipeOptions]::CurrentUserOnly)
try
{
    $pipe.Connect(3000)
    $writer = [IO.StreamWriter]::new($pipe, [Text.UTF8Encoding]::new($false), 4096, $true)
    $reader = [IO.StreamReader]::new($pipe, [Text.UTF8Encoding]::new($false), $false, 4096, $true)
    $writer.AutoFlush = $true
    $writer.WriteLine((@{ Method = $Method; Payload = $Json } | ConvertTo-Json -Compress))
    $response = $reader.ReadLine() | ConvertFrom-Json
    if (-not $response.Ok)
    {
        throw $response.Error
    }
    $response.Payload | ConvertFrom-Json
}
finally
{
    if ($writer) { $writer.Dispose() }
    if ($reader) { $reader.Dispose() }
    $pipe.Dispose()
}
