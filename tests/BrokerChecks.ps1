$ErrorActionPreference = 'Stop'
$broker = Join-Path $PSScriptRoot '../XBsync/Assets/Xbox/native_storage_broker.ps1'
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path $broker), [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw ($errors | Format-List Message,ErrorId,Extent | Out-String) }
$launcher = Join-Path $PSScriptRoot '../XBsync/Assets/Xbox/launch_xbox_app_broker.ps1'
$null = [System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path $launcher), [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw ($errors | Format-List Message,ErrorId,Extent | Out-String) }
foreach ($name in @('Test-BrokerUrl', 'Test-ScopedStorageUrl')) {
    $fn = $ast.FindAll({param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name}, $true)
    if (@($fn).Count -ne 1) { throw "Missing scope function $name" }
    . ([scriptblock]::Create($fn[0].Extent.Text))
}
$root = 'https://titlestorage.xboxlive.com/connectedstorage/users/xuid(123)/scids/12345678-1234-1234-1234-123456789abc'
foreach ($pair in @(@('GET',$root), @('HEAD',"$root/file%2Cbinary"), @('PUT',"$root/lock?friendlyName=XBsync"), @('DELETE',"$root/lock?newSavesUploaded=false"), @('POST',"$root/atoms/123?commit=true"))) {
    if (-not (Test-ScopedStorageUrl $pair[1] $pair[0] $root)) { throw "Valid selected-title request was rejected" }
}
foreach ($pair in @(@('PUT',$root.Replace('xuid(123)','xuid(999)')), @('GET',"${root}extra/file"), @('GET',"$root/%2e%2e/file"), @('GET',$root.Replace('https:','http:')), @('GET',"$root/file#fragment"), @('DELETE',"$root/file"), @('PATCH',"$root/file"))) {
    if (Test-ScopedStorageUrl $pair[1] $pair[0] $root) { throw "Out-of-scope request was accepted" }
}
Write-Host 'PASS: Both broker scripts parse; selected-title methods accepted; cross-account, traversal and unsupported operations rejected.'
