$ErrorActionPreference='Stop'
$key=[Environment]::GetEnvironmentVariable('OBSTACLE_LIVE_KEY','User')
if(!$key){throw 'No publishing key'}
$root="https://live.snowbaby-sports.online:8443/e/$([guid]::NewGuid().ToString('N'))/"
Write-Output $root
$board='{"name":"雪上追逐公开测试赛 · 虚构数据","sport":"单板障碍追逐","flights":[{"name":"体验组","stage":"PK 决赛","active":true,"done":4,"total":4,"starts":[{"title":"资格赛","columns":["顺序","号码","状态"],"rows":[["1","101","已确认"],["2","102","已确认"],["3","103","已确认"],["4","104","已确认"]]}],"results":[{"title":"资格赛排名","columns":["排名","号码","用时"],"rows":[["1","102","36.72"],["2","104","37.21"],["3","101","37.32"],["4","103","37.80"]]}],"matches":[{"title":"大决赛","columns":["位置","号码","状态"],"rows":[["1","102","待出发"],["2","104","待出发"],["3","101","待出发"],["4","103","待出发"]]}]}]}'
$r=Invoke-WebRequest ($root+'snapshot') -MaximumRedirection 0 -TimeoutSec 12 -Method Post -ContentType 'application/json' -Body ([Text.Encoding]::UTF8.GetBytes($board)) -Headers @{Authorization="Bearer $key"}
if($r.StatusCode -ne 204){throw 'publish failed'}
(Invoke-RestMethod ($root+'snapshot')).name
(Invoke-WebRequest $root).StatusCode
Add-Type -Path "$PSScriptRoot/../../artifacts/windows-0.7.17/QRCoder.dll"
$qr=[QRCoder.QRCodeGenerator]::new()
$data=$qr.CreateQrCode($root,[QRCoder.QRCodeGenerator+ECCLevel]::M)
[IO.File]::WriteAllBytes("$PSScriptRoot/../../artifacts/live-demo.png",[QRCoder.PngByteQRCode]::new($data).GetGraphic(8))