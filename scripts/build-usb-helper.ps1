param([string]$Python='python')
$ErrorActionPreference='Stop'
$taskRoot=Split-Path $PSScriptRoot -Parent
$taskDeps=Join-Path $taskRoot '.tools\usb-pair-build'
$taskSdk=Join-Path $taskRoot '.tools\ios-usb-min'
$taskOutput=Join-Path $taskRoot 'artifacts\usb-helper'
$taskWork=Join-Path $taskRoot '.tools\usb-pair-work'
$taskSource=Join-Path $taskRoot 'usb\auto_pair.py'
$taskRequirements=Join-Path $taskRoot 'usb\requirements.txt'
$taskHash=(Get-FileHash -LiteralPath $taskSource -Algorithm SHA256).Hash
$taskRequirementsHash=(Get-FileHash -LiteralPath $taskRequirements -Algorithm SHA256).Hash
$taskBuilderHash=(Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash
$taskManifest=Join-Path $taskOutput 'build-manifest.json'
$taskExe=Join-Path $taskOutput 'ObstacleTimer.UsbPair.exe'
if((Test-Path -LiteralPath $taskManifest) -and (Test-Path -LiteralPath $taskExe)){
 $taskOld=Get-Content -LiteralPath $taskManifest -Raw|ConvertFrom-Json
 if($taskOld.sourceSha256 -eq $taskHash -and $taskOld.requirementsSha256 -eq $taskRequirementsHash -and $taskOld.builderSha256 -eq $taskBuilderHash -and $taskOld.sha256 -eq (Get-FileHash -LiteralPath $taskExe).Hash){Write-Host 'Verified cached USB connection helper';return}
}
New-Item -ItemType Directory -Path $taskDeps,$taskOutput,$taskWork -Force|Out-Null
if(!(Test-Path -LiteralPath (Join-Path $taskSdk 'pymobiledevice3\__init__.py'))){
 & $Python -m pip install --target $taskDeps -r $taskRequirements
 if($LASTEXITCODE -ne 0){throw 'USB helper dependencies could not be installed'}
 $taskSdk=$taskDeps
}elseif(!(Test-Path -LiteralPath (Join-Path $taskDeps 'PyInstaller\__init__.py'))){
 & $Python -m pip install --target $taskDeps 'pyinstaller==6.22.3'
 if($LASTEXITCODE -ne 0){throw 'USB helper build tool could not be installed'}
}
$taskOldPath=$env:PYTHONPATH
try{
 # pip --target does not process pywin32.pth; add its extension/library paths explicitly.
 $taskPaths=@($taskDeps,$taskSdk)
 foreach($taskBase in @($taskDeps,$taskSdk)){foreach($taskPart in @('win32','win32\lib','pywin32_system32')){$taskPath=Join-Path $taskBase $taskPart;if(Test-Path -LiteralPath $taskPath){$taskPaths+=$taskPath}}}
 $env:PYTHONPATH=$taskPaths -join ';'
 & $Python -m PyInstaller --noconfirm --onefile --name ObstacleTimer.UsbPair --distpath $taskOutput --workpath $taskWork --specpath $taskWork --paths $taskSdk --collect-data pymobiledevice3 --copy-metadata pymobiledevice3 --hidden-import pymobiledevice3.osu.win_util $taskSource
 if($LASTEXITCODE -ne 0){throw 'USB helper compilation failed'}
 & $taskExe --self-test
 if($LASTEXITCODE -ne 0){throw 'Packaged USB helper could not load its USB services'}
 $taskLicense=Join-Path $taskSdk 'pymobiledevice3-11.66.0.dist-info\licenses\LICENSE'
 if(!(Test-Path -LiteralPath $taskLicense)){throw 'USB library license is missing'}
 Copy-Item -LiteralPath $taskLicense -Destination (Join-Path $taskOutput 'pymobiledevice3.LICENSE.txt') -Force
 Copy-Item -LiteralPath (Join-Path $taskRoot 'usb\NOTICE.txt') -Destination $taskOutput -Force
 [pscustomobject]@{sourceSha256=$taskHash;requirementsSha256=$taskRequirementsHash;builderSha256=$taskBuilderHash;sha256=(Get-FileHash -LiteralPath $taskExe -Algorithm SHA256).Hash;usbLibrary='pymobiledevice3-11.66.0';builder='PyInstaller-6.22.3'}|ConvertTo-Json|Set-Content -LiteralPath $taskManifest -Encoding UTF8
}finally{$env:PYTHONPATH=$taskOldPath}
