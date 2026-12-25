$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path "benchmarks/results" | Out-Null

function Clear-Toxic([string]$Name) {
    curl.exe -s -X DELETE "http://127.0.0.1:8474/proxies/llm-primary/toxics/$Name" | Out-Null
}

function Schedule-LatencyToxic([string]$Name, [int]$DelayBeforeSec, [int]$LatencyMs, [int]$DurationSec) {
    return Start-Job -ScriptBlock {
        param($n, $d, $lat, $dur)
        Start-Sleep -Seconds $d
        $body = "{`"name`":`"$n`",`"type`":`"latency`",`"stream`":`"downstream`",`"toxicity`":1.0,`"attributes`":{`"latency`":$lat,`"jitter`":0}}"
        $body | curl.exe -s -X POST "http://127.0.0.1:8474/proxies/llm-primary/toxics" -H "Content-Type: application/json" --data-binary "@-" | Out-Null
        Start-Sleep -Seconds $dur
        curl.exe -s -X DELETE "http://127.0.0.1:8474/proxies/llm-primary/toxics/$n" | Out-Null
    } -ArgumentList $Name, $DelayBeforeSec, $LatencyMs, $DurationSec
}

Write-Host "`n=== PoC 1A: Closed-Model (constant-vus) during 1.5s Toxiproxy stall ===" -ForegroundColor Yellow
$j1 = Schedule-LatencyToxic "poc1_stall" 6 1500 3
try {
    k6 run benchmarks/k6/poc1_closed_vus.js --summary-export=benchmarks/results/poc1-closed.json
} finally {
    $j1 | Wait-Job | Remove-Job
    Clear-Toxic "poc1_stall"
}

Start-Sleep -Seconds 2

Write-Host "`n=== PoC 1B: Open-Model (constant-arrival-rate) during IDENTICAL 1.5s stall ===" -ForegroundColor Cyan
$j2 = Schedule-LatencyToxic "poc1_stall" 6 1500 3
try {
    k6 run benchmarks/k6/poc1_open_arrival.js --summary-export=benchmarks/results/poc1-open.json
} finally {
    $j2 | Wait-Job | Remove-Job
    Clear-Toxic "poc1_stall"
}

Start-Sleep -Seconds 2

Write-Host "`n=== PoC 2: Hung-Stream (6s stall) -> 2s TTFT Timeout + Circuit-Broken Failover ===" -ForegroundColor Cyan
$j3 = Schedule-LatencyToxic "poc2_hang" 5 6000 10
try {
    k6 run benchmarks/k6/poc2_failover.js --summary-export=benchmarks/results/poc2-failover.json
} finally {
    $j3 | Wait-Job | Remove-Job
    Clear-Toxic "poc2_hang"
}

Write-Host "`nWaiting 32s for llm-primary circuit breaker cooldown before PoC 3..." -ForegroundColor Yellow
Start-Sleep -Seconds 23

Write-Host "`n=== PoC 3: Runaway Agent Burst (120 RPS Tier-2) vs Critical Tier-0 Survival ===" -ForegroundColor Cyan
k6 run benchmarks/k6/poc3_priority_shed.js --summary-export=benchmarks/results/poc3-priority-shed.json

Write-Host "`nAll PoC benchmarks complete! Raw JSON saved in benchmarks/results/." -ForegroundColor Green