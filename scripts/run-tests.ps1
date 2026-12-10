# 用批处理跑 EditMode 测试（不改工程、不开编辑器）
param(
    [string]$Unity = "C:/Program Files/Unity/Hub/Editor/2022.3.62f3c1/Editor/Unity.exe",
    [string]$Project = "."
)
$ErrorActionPreference = "Stop"
$results = Join-Path $Project "test-results.xml"
Remove-Item (Join-Path $Project "Temp/UnityLockfile") -ErrorAction SilentlyContinue

& $Unity -batchmode -nographics -projectPath $Project `
    -runTests -testPlatform EditMode `
    -testResults $results -logFile (Join-Path $Project "unity-test.log")

if (-not (Test-Path $results)) { throw "没有生成 test-results.xml，先看 unity-test.log" }
[xml]$xml = Get-Content $results
$run = $xml.'test-run'
Write-Host ("total={0} passed={1} failed={2} result={3}" -f $run.total, $run.passed, $run.failed, $run.result)
if ($run.failed -ne "0") { exit 1 }
