# Websocket_log mesajlarını istasyonlara türet
$pipePrefix = "cv_sim_"
$tempOut = Join-Path $env:TEMP "wslog_$([guid]::NewGuid().ToString('N')).txt"

Write-Host "Veritabanından mesajlar çekiliyor..."
$proc = Start-Process -FilePath "mysql" -ArgumentList "-h 10.25.77.152 -P 3306 -u cvdev -p3p1i07suG/ob/I6O cvdev --batch -e `"SELECT StationCode, Message FROM Websocket_log WHERE CreatedTime > '2026-09-01' AND SessionId IS NOT NULL ORDER BY CreatedTime`"" -NoNewWindow -Wait -PassThru -RedirectStandardOutput $tempOut -RedirectStandardError "NUL"

$lines = Get-Content $tempOut -ErrorAction SilentlyContinue | Where-Object { $_ -match "`t" }
Write-Host "Toplam mesaj: $($lines.Count)"

$success = 0
$fail = 0

foreach ($line in $lines) {
    $tabIdx = $line.IndexOf("`t")
    if ($tabIdx -lt 0) { continue }

    $stationCode = $line.Substring(0, $tabIdx).Trim()
    $messageJson = $line.Substring($tabIdx + 1).Trim()

    if ([string]::IsNullOrEmpty($stationCode) -or [string]::IsNullOrEmpty($messageJson)) { continue }

    $action = "MeterValues"

    $pipeName = $pipePrefix + $stationCode
    try {
        $client = New-Object System.IO.Pipes.NamedPipeClientStream(".", $pipeName, [System.IO.Pipes.PipeDirection]::InOut)
        $client.Connect(2000)

        $req = @{ cmd = "sendraw"; json = "$action|$messageJson" } | ConvertTo-Json -Compress
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($req + "`n")
        $client.Write($bytes, 0, $bytes.Length)
        $client.Flush()

        $buf = New-Object byte[] 4096
        $read = $client.Read($buf, 0, $buf.Length)
        $client.Close()
        $client.Dispose()

        $success++
        if ($success % 100 -eq 0) { Write-Host "  [$success/$($lines.Count)] $stationCode → $action" }
    }
    catch {
        $fail++
        if ($fail -le 3) { Write-Host "  HATA: $stationCode" -ForegroundColor Red }
    }
}

Remove-Item -Force -ErrorAction SilentlyContinue $tempOut
Write-Host ""
Write-Host "=== Tamamlandı ==="
Write-Host "Başarılı: $success"
Write-Host "Başarısız: $fail"
