#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Executable,

    [Parameter(Mandatory)]
    [string] $Version,

    [Parameter(Mandatory)]
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
if ($Version -cnotmatch '\A(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\z') {
    throw 'Version must use the major.minor.patch format.'
}

$source = Get-Item -LiteralPath $Executable
if ($source.PSIsContainer -or $source.Extension -ine '.exe' -or
    $source.VersionInfo.FileVersion -ne "$Version.0" -or $source.Length -le 0 -or $source.Length -gt 1GB) {
    throw 'Expected a published Shalala executable matching the requested version and size limit.'
}

$outputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$keyName = 'Shalala Desktop Release v1'
$provider = [System.Security.Cryptography.CngProvider]::MicrosoftSoftwareKeyStorageProvider
$publicKey = 'MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAECxr4AOn7/FPoA3ikQyGtDeJEECX//K8JRIvhczb1LXaTJl/cIXjC1n3iyPgHVc6EM14G+i0gSf0ZMQ5qkBwGeQ=='
$key = [System.Security.Cryptography.CngKey]::Open($keyName, $provider)
try {
    $signer = [System.Security.Cryptography.ECDsaCng]::new($key)
    try {
        if ([Convert]::ToBase64String($signer.ExportSubjectPublicKeyInfo()) -cne $publicKey) {
            throw 'The Windows user key does not match the key trusted by the updater.'
        }

        [void] [System.IO.Directory]::CreateDirectory($outputPath)
        $stagedExe = Join-Path $outputPath "Shalala-$Version.exe"
        $manifestPath = Join-Path $outputPath 'latest.json'
        if ((Test-Path -LiteralPath $stagedExe) -or (Test-Path -LiteralPath $manifestPath)) {
            throw 'Choose an empty staging directory.'
        }

        [System.IO.File]::Copy($source.FullName, $stagedExe)
        $payload = [ordered] @{
            Schema = 1
            Runtime = 'win-x64'
            Version = $Version
            ExpiresAt = [DateTimeOffset]::UtcNow.AddDays(90).ToString('O')
            Size = (Get-Item -LiteralPath $stagedExe).Length
            Sha256 = (Get-FileHash -LiteralPath $stagedExe -Algorithm SHA256).Hash
        } | ConvertTo-Json -Compress
        $bytes = [Text.Encoding]::UTF8.GetBytes($payload)
        $signature = $signer.SignData($bytes, [System.Security.Cryptography.HashAlgorithmName]::SHA256,
            [System.Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
        $manifest = [ordered] @{
            Payload = [Convert]::ToBase64String($bytes)
            Signature = [Convert]::ToBase64String($signature)
        } | ConvertTo-Json -Compress
        [System.IO.File]::WriteAllText($manifestPath, $manifest)
    }
    finally {
        $signer.Dispose()
    }
}
finally {
    $key.Dispose()
}
