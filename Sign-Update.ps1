#Requires -Version 7.2
[CmdletBinding(DefaultParameterSetName='Sign')]
param(
 [Parameter(Mandatory,ParameterSetName='Initialize')][switch]$Initialize,
 [Parameter(Mandatory,ParameterSetName='Backup')][string]$Backup,
 [Parameter(ParameterSetName='Sign')][string]$EncryptedKey,
 [Parameter(Mandatory,ParameterSetName='Sign')][string]$Exe,
 [Parameter(Mandatory,ParameterSetName='Sign')][string]$Notes,
 [Parameter(Mandatory,ParameterSetName='Sign')][string]$OutDir
)
$ErrorActionPreference='Stop'
$name='SoundOS.Update.P256.v1'
$pin=Join-Path $PSScriptRoot 'Services/UpdateKey.cs'
$key=$null
if ($EncryptedKey) {
 $ecdsa=[Security.Cryptography.ECDsa]::Create()
 $secret=Read-Host 'Offline key password' -AsSecureString
 try {
  $ecdsa.ImportFromEncryptedPem((Get-Content -LiteralPath $EncryptedKey -Raw),[Net.NetworkCredential]::new('', $secret).Password)
 } finally { $secret.Dispose() }
} elseif (![Security.Cryptography.CngKey]::Exists($name)) {
 if (!$Initialize -or (Test-Path $pin)) {throw 'Original signing key required. Do not replace the public key.'}
 $opts=[Security.Cryptography.CngKeyCreationParameters]::new()
 $opts.ExportPolicy=[Security.Cryptography.CngExportPolicies]::AllowExport
 $key=[Security.Cryptography.CngKey]::Create([Security.Cryptography.CngAlgorithm]::ECDsaP256,$name,$opts)
} else {$key=[Security.Cryptography.CngKey]::Open($name)}
if ($key) {$ecdsa=[Security.Cryptography.ECDsaCng]::new($key)}
try {
 $pub=[Convert]::ToBase64String($ecdsa.ExportSubjectPublicKeyInfo())
 $source='namespace MultiAudioRouter.Services; internal static class UpdateKey { internal const string Public = "'+$pub+'"; }'
 if (Test-Path $pin) {
   if ((Get-Content $pin -Raw).Trim() -cne $source) {throw 'Signing key mismatch'}
 } elseif ($Initialize) {Set-Content $pin $source -Encoding utf8NoBOM}
 else {throw 'Missing pinned key'}
 if ($Initialize) {Write-Output 'Local signing key ready. Only the public key is in the project.'; return}
 if ($Backup) {
   $path=[IO.Path]::GetFullPath($Backup)
   if ($path.StartsWith($PSScriptRoot+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) {throw 'Use an offline folder outside the repository'}
   $secret=Read-Host 'Choose a strong backup password (16+ characters)' -AsSecureString
   try {
     if ($secret.Length -lt 16) {throw 'Password too short'}
     $pbe=[Security.Cryptography.PbeParameters]::new('TripleDes3KeyPkcs12',[Security.Cryptography.HashAlgorithmName]::SHA1,200000)
     $pem=$ecdsa.ExportEncryptedPkcs8PrivateKeyPem([Net.NetworkCredential]::new('', $secret).Password,$pbe)
     $copy=[Security.Cryptography.ECDsa]::Create()
     try {
       $copy.ImportFromEncryptedPem($pem,[Net.NetworkCredential]::new('', $secret).Password)
       if ([Convert]::ToBase64String($copy.ExportSubjectPublicKeyInfo()) -cne $pub) {throw 'Invalid backup'}
       $strong=[Security.Cryptography.PbeParameters]::new('Aes256Cbc',[Security.Cryptography.HashAlgorithmName]::SHA256,600000)
       $data=$copy.ExportEncryptedPkcs8PrivateKeyPem([Net.NetworkCredential]::new('', $secret).Password,$strong)
       $stream=[IO.File]::Open($path,'CreateNew','Write','None')
       try {$stream.Write([Text.Encoding]::ASCII.GetBytes($data))} finally {$stream.Dispose()}
     } finally {$copy.Dispose()}
   } finally { $secret.Dispose() }
   return
 }
 $file=Get-Item -LiteralPath $Exe
 $version=$file.VersionInfo.ProductVersion
 if ($version -cnotmatch '^\d+\.\d+\.\d+(-(beta|preview|rc)\.\d+)?$' -or $file.Name -ine 'SoundOS.exe' -or $file.Length -lt 10485760) {throw 'Expected a published SoundOS.exe with a supported ProductVersion'}
 $text=[IO.File]::ReadAllText((Resolve-Path -LiteralPath $Notes).Path)
 if ($text.Length -gt 8000) {throw 'Release notes too long'}
 $out=[IO.Directory]::CreateDirectory($OutDir).FullName
 $dest=Join-Path $out 'SoundOS.exe'
 [IO.File]::Copy($file.FullName,$dest,$false)
 $json=[ordered]@{Version=$version;Size=$file.Length;Sha256=(Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash;Notes=$text} | ConvertTo-Json -Compress
 $data=[Text.Encoding]::UTF8.GetBytes($json)
 $sig=$ecdsa.SignData($data,[Security.Cryptography.HashAlgorithmName]::SHA256)
 if (!$ecdsa.VerifyData($data,$sig,[Security.Cryptography.HashAlgorithmName]::SHA256)) {throw 'Signature self-check failed'}
 [IO.File]::WriteAllBytes((Join-Path $out 'SoundOS.update.json'),$data)
 [IO.File]::WriteAllBytes((Join-Path $out 'SoundOS.update.sig'),$sig)
 Write-Output "Local files only. Tag v$version"
} finally {$ecdsa.Dispose();if ($key) {$key.Dispose()}}
