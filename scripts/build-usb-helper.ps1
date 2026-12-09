param([string]$Python='python')
$ErrorActionPreference='Stop'
$taskRoot=Split-Path $PSScriptRoot -Parent
$taskOutput=Join-Path $taskRoot 'artifacts\usb-helper'
$taskWork=Join-Path $taskRoot '.tools\usb-pair-work'
$taskSource=Join-Path $taskRoot 'usb\auto_pair.py'
$taskRequirements=Join-Path $taskRoot 'usb\requirements.txt'
$taskLockWriter=Join-Path $taskRoot 'usb\lock_dependencies.py'
$taskHash=(Get-FileHash -LiteralPath $taskSource -Algorithm SHA256).Hash
$taskLockWriterHash=(Get-FileHash -LiteralPath $taskLockWriter -Algorithm SHA256).Hash
$taskRequirementsHash=(Get-FileHash -LiteralPath $taskRequirements -Algorithm SHA256).Hash
$taskBuilderHash=(Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash
$taskManifest=Join-Path $taskOutput 'build-manifest.json'
$taskExe=Join-Path $taskOutput 'ObstacleTimer.UsbPair.exe'
$taskPythonId=& $Python -c 'import sys,sysconfig; print(sys.implementation.cache_tag+"-"+sysconfig.get_platform()+"-"+str(sys.version_info.micro))'
if($LASTEXITCODE -ne 0 -or $taskPythonId -notmatch '^cpython-3\d{1,2}-win-amd64-\d+$'){
 throw 'USB helper build requires 64-bit Windows CPython'
}
New-Item -ItemType Directory -Path $taskWork,$taskOutput -Force|Out-Null
$taskInputBytes=[Text.Encoding]::UTF8.GetBytes("$taskRequirementsHash|$taskBuilderHash|$taskLockWriterHash|$taskPythonId")
$taskSha=[Security.Cryptography.SHA256]::Create()
try { $taskInputHash=[BitConverter]::ToString($taskSha.ComputeHash($taskInputBytes)).Replace('-','') }
finally { $taskSha.Dispose() }
$taskLock=Join-Path $taskWork "requirements-$taskInputHash.lock"
$taskPip=Join-Path $taskWork 'pip-26.2.1'
$taskIndex='https://pypi.org/simple'
$taskCutoff='2026-12-09T00:00:00Z'
$taskOldPath=$env:PYTHONPATH
try {
 if(!(Test-Path -LiteralPath (Join-Path $taskPip 'pip-26.2.1.dist-info'))){
  & $Python -m pip --isolated install --only-binary=:all: --no-deps --index-url $taskIndex --target $taskPip 'pip==26.2.1'
  if($LASTEXITCODE -ne 0){throw 'USB dependency resolver could not be installed'}
 }
 $env:PYTHONPATH=$taskPip
 if(!(Test-Path -LiteralPath $taskLock)){
  $taskReport=Join-Path $taskWork ("pip-report-"+[guid]::NewGuid().ToString()+".json")
  $taskDraft=$taskReport+".lock"
  try {
   & $Python -S -m pip --isolated install --dry-run --ignore-installed --only-binary=:all: --index-url $taskIndex --uploaded-prior-to $taskCutoff --report $taskReport -r $taskRequirements
   if($LASTEXITCODE -ne 0){throw 'USB dependency resolution failed'}
   & $Python $taskLockWriter $taskReport $taskDraft
   if($LASTEXITCODE -ne 0){throw 'USB dependency lock could not be generated'}
   Move-Item -LiteralPath $taskDraft -Destination $taskLock
  } finally {
   Remove-Item -LiteralPath $taskReport,$taskDraft -Force -ErrorAction SilentlyContinue
  }
 }
 $taskResolvedHash=(Get-FileHash -LiteralPath $taskLock -Algorithm SHA256).Hash
 $taskDeps=Join-Path $taskWork "deps-$taskResolvedHash"
 $taskSdk=$taskDeps
 $taskPublishedLock=Join-Path $taskOutput 'requirements.lock'
 if((Test-Path -LiteralPath $taskManifest) -and (Test-Path -LiteralPath $taskExe) -and (Test-Path -LiteralPath $taskPublishedLock)){
  $taskOld=Get-Content -LiteralPath $taskManifest -Raw|ConvertFrom-Json
  if($taskOld.sourceSha256 -eq $taskHash -and $taskOld.resolvedSha256 -eq $taskResolvedHash -and $taskOld.python -eq $taskPythonId -and $taskOld.builderSha256 -eq $taskBuilderHash -and $taskOld.sha256 -eq (Get-FileHash -LiteralPath $taskExe).Hash -and $taskResolvedHash -eq (Get-FileHash -LiteralPath $taskPublishedLock).Hash){Write-Host 'Verified cached USB connection helper';return}
 }
 $taskDependencyStamp=Join-Path $taskDeps 'installed'
 if(!(Test-Path -LiteralPath $taskDependencyStamp)){
  $taskStage=Join-Path $taskWork ("deps-install-"+[guid]::NewGuid().ToString())
  try {
   & $Python -S -m pip --isolated install --only-binary=:all: --require-hashes --no-deps --index-url $taskIndex --target $taskStage -r $taskLock
   if($LASTEXITCODE -ne 0){throw 'Locked USB dependencies could not be installed'}
   New-Item -ItemType File -Path (Join-Path $taskStage 'installed') | Out-Null
   Move-Item -LiteralPath $taskStage -Destination $taskDeps
  } finally {
   if(Test-Path -LiteralPath $taskStage){Remove-Item -LiteralPath $taskStage -Force -Recurse}
  }
 }
 # pip --target does not process pywin32.pth; add its extension/library paths explicitly.
 $taskPaths=@($taskDeps,$taskSdk)
 foreach($taskBase in @($taskDeps,$taskSdk)){foreach($taskPart in @('win32','win32\lib','pywin32_system32')){$taskPath=Join-Path $taskBase $taskPart;if(Test-Path -LiteralPath $taskPath){$taskPaths+=$taskPath}}}
 $env:PYTHONPATH=$taskPaths -join ';'
 & $Python -S -m PyInstaller --noconfirm --onefile --name ObstacleTimer.UsbPair --distpath $taskOutput --workpath (Join-Path $taskWork "build-$taskResolvedHash") --specpath $taskWork --paths $taskSdk --collect-data pymobiledevice3 --copy-metadata pymobiledevice3 --hidden-import pymobiledevice3.osu.win_util $taskSource
 if($LASTEXITCODE -ne 0){throw 'USB helper compilation failed'}
 & $taskExe --self-test
 if($LASTEXITCODE -ne 0){throw 'Packaged USB helper could not load its USB services'}
 $taskLicense=Join-Path $taskSdk 'pymobiledevice3-11.66.0.dist-info\licenses\LICENSE'
 if(!(Test-Path -LiteralPath $taskLicense)){throw 'USB library license is missing'}
 Copy-Item -LiteralPath $taskLicense -Destination (Join-Path $taskOutput 'pymobiledevice3.LICENSE.txt') -Force
 Copy-Item -LiteralPath (Join-Path $taskRoot 'usb\NOTICE.txt') -Destination $taskOutput -Force
 Copy-Item -LiteralPath $taskLock -Destination $taskPublishedLock -Force
 [pscustomobject]@{resolvedSha256=$taskResolvedHash;python=$taskPythonId;sourceSha256=$taskHash;requirementsSha256=$taskRequirementsHash;builderSha256=$taskBuilderHash;sha256=(Get-FileHash -LiteralPath $taskExe -Algorithm SHA256).Hash;usbLibrary='pymobiledevice3-11.66.0';builder='PyInstaller-6.22.3'}|ConvertTo-Json|Set-Content -LiteralPath $taskManifest -Encoding UTF8
}finally{$env:PYTHONPATH=$taskOldPath}
