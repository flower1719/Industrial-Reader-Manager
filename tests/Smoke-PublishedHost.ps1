#requires -Version 7.4
<# 使用独立数据目录及本机回环端口，验证发布包，不读取现场 appsettings、设备或数据库。
   pwsh -NoProfile -File tests/Smoke-PublishedHost.ps1 -PublishDirectory publish/win-x64-v1.3.9 #>
param([Parameter(Mandatory)][string]$PublishDirectory)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module Microsoft.PowerShell.Utility
$exe = (Get-Item -LiteralPath (Join-Path $PublishDirectory 'ReaderCollector.Host.exe')).FullName
$work = [IO.Directory]::CreateTempSubdirectory('ReaderCollector-Smoke-')
$server = $null
$reader = $null
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)

function Assert-SmokeResult([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Invoke-SmokeApi([string]$Path, [string]$Method = 'GET', $Body = $null, [int]$Expected = 200) {
    $options = @{
        Uri = "$baseUrl/api/$Path"; Method = $Method; WebSession = $session
        NoProxy = $true; MaximumRedirection = 0; TimeoutSec = 10
        SkipHttpErrorCheck = $true; StatusCodeVariable = 'status'
    }
    if ($null -ne $Body) {
        $options.ContentType = 'application/json'
        $options.Body = ConvertTo-Json -InputObject $Body -Compress
    }
    $result = Invoke-RestMethod @options
    Assert-SmokeResult ($status -eq $Expected) "$Method /api/$Path 返回 HTTP $status，预期 $Expected"
    return $result
}

function Start-SmokeHost {
    # 从空目录启动，切断可能指向旧数据库、外部端口或 SQL 实例的环境变量。
    $environment = @{}
    Get-ChildItem Env: | Where-Object Name -Match '^(Collector|SqlServerSink|Kestrel|ASPNETCORE_|DOTNET_|Logging)' |
        ForEach-Object { $environment[$_.Name] = $null }
    $arguments = @('--urls=http://127.0.0.1:0', '--SqlServerSink:Enabled=false',
        "--Collector:BaseDirectory=""$($work.FullName)""", '--Logging:LogLevel:Microsoft.Hosting.Lifetime=Information')
    $stdout = Join-Path $work.FullName 'stdout.log'
    $script:session = [Microsoft.PowerShell.Commands.WebRequestSession]::new()
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $script:server = Start-Process -FilePath $exe -WorkingDirectory $work.FullName -ArgumentList $arguments `
        -Environment $environment -WindowStyle Hidden -RedirectStandardOutput $stdout `
        -RedirectStandardError (Join-Path $work.FullName 'stderr.log') -PassThru
    while ($timer.Elapsed.TotalSeconds -lt 20) {
        if ($server.HasExited) { throw "Host 启动失败，退出码 $($server.ExitCode)" }
        if ((Get-Content -LiteralPath $stdout -Raw) -match 'Now listening on: (http://127\.0\.0\.1:\d+)') {
            $script:baseUrl = $Matches[1]
            $health = Invoke-SmokeApi 'health'
            $script:startupMs = $timer.ElapsedMilliseconds
            Assert-SmokeResult ($health.status -eq 'Healthy' -and $health.databaseHealthy -and -not $health.sqlServerEnabled) '健康检查或 SQL 开关状态异常'
            Assert-SmokeResult ($health.workingSetMb -gt 0 -and $health.managedHeapMb -gt 0) '未采集到内存指标'
            return $health
        }
        Start-Sleep -Milliseconds 25
    }
    throw '等待 Host 监听回环端口超时'
}

function Stop-SmokeHost {
    if ($null -eq $server) { return }
    if (-not $server.HasExited) { $server.Kill() }
    Assert-SmokeResult ($server.WaitForExit(5000)) '临时 Host 未按时退出'
    $server.Dispose()
    $session.Dispose()
    $script:server = $null
}

try {
    $health = Start-SmokeHost
    $coldStartMs = $startupMs
    foreach ($asset in @('/', '/app.js', '/styles.css')) {
        $response = Invoke-WebRequest -Uri "$baseUrl$asset" -NoProxy -MaximumRedirection 0 -TimeoutSec 5
        Assert-SmokeResult ($response.StatusCode -eq 200 -and $response.RawContentLength -gt 0) "无法加载前端资源 $asset"
    }
    $configPath = 'database/config'
    $null = Invoke-SmokeApi $configPath -Expected 401
    $credentials = @{ accessKey = [guid]::NewGuid().ToString('N') }
    $null = Invoke-SmokeApi 'auth/init' POST $credentials
    $initial = Invoke-SmokeApi $configPath
    $expectedDb = Join-Path $work.FullName 'data/collector.db'
    Assert-SmokeResult ($initial.sqliteDatabasePath -eq $expectedDb -and $initial.sqliteJournalMode -eq 'WAL') 'SQLite 隔离失败'

    # 仅测试草稿。使用脚本自己的普通 TCP 监听器模拟无响应 SQL，绝不连接真实 SQL。
    $listener.Start()
    $probe = $listener.AcceptTcpClientAsync()
    $settings = @{
        sqlServerEnabled = $false; globalIngestDedupWindowSeconds = 10
        sqlServerBatchSize = 73; sqlServerBatchFlushIntervalMs = 200
        sqlServerCommandTimeoutSeconds = 10; sqliteRetentionDays = 30; logRetentionDays = 7
    }
    $draft = $settings + @{
        sqlServerTableName = 'dbo.SMOKE_DRAFT'
        sqlServerCustomConnectionString = "Server=tcp:127.0.0.1,$($listener.LocalEndpoint.Port);Connect Timeout=1;Pooling=False"
    }
    $test = Invoke-SmokeApi 'database/test' POST $draft
    Assert-SmokeResult (-not $test.healthy -and $test.tableName -eq $draft.sqlServerTableName -and $probe.IsCompletedSuccessfully) '本机 SQL 草稿探测未按预期失败'
    $probe.Result.Dispose()
    $listener.Stop()
    $afterTest = Invoke-SmokeApi $configPath
    Assert-SmokeResult ($afterTest.sqlServerTableName -eq $initial.sqlServerTableName -and -not $afterTest.sqlServerUsingCustomConnectionString) '草稿污染了当前配置'

    $settings.sqlServerPassword = [guid]::NewGuid().ToString('N')
    $saved = Invoke-SmokeApi $configPath PUT $settings
    Assert-SmokeResult ($saved.sqlServerBatchSize -eq 73 -and -not $saved.sqlServerEnabled) '配置保存失败'
    Stop-SmokeHost
    $null = Start-SmokeHost
    $null = Invoke-SmokeApi 'auth/login' POST $credentials
    $loaded = Invoke-SmokeApi $configPath
    Assert-SmokeResult ($loaded.globalIngestDedupWindowSeconds -eq 10 -and $loaded.sqlServerBatchSize -eq 73) '重启后配置未保留'
    foreach ($view in @($saved, $loaded)) {
        Assert-SmokeResult ($view.sqlServerHasPassword -and ($view | ConvertTo-Json) -notmatch $settings.sqlServerPassword) '密码脱敏验证失败'
    }

    $listener.Start()
    $device = @{
        deviceId = 'SMOKE01'; deviceName = 'Loopback'; protocolKey = 'Generic.TcpClient'
        host = '127.0.0.1'; port = $listener.LocalEndpoint.Port; isEnabled = $true
        dedupWindowSeconds = -1; tailDelimiter = '\r\n'; encodingName = 'ASCII'
        noReadTokens = 'NoRead,NR'; ignoreNoRead = $true
    }
    $created = Invoke-SmokeApi 'devices' POST $device 201
    Assert-SmokeResult $created.ignoreNoRead '常驻模式未启用'
    $reader = $listener.AcceptTcpClientAsync().WaitAsync([TimeSpan]::FromSeconds(8)).GetAwaiter().GetResult()
    $idle = "NR`r`nNoRead`r`n" * 500
    $bytes = [Text.Encoding]::ASCII.GetBytes("PANEL-A`r`n" + $idle + "PANEL-B`r`nPANEL-A`r`nPANEL-C`r`n")
    $reader.GetStream().Write($bytes, 0, $bytes.Length)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 75
        $history = Invoke-SmokeApi 'logs/barcodes?deviceId=SMOKE01'
        $codes = @($history.items | ForEach-Object { $_.barcode } | Sort-Object)
    } while ('PANEL-C' -notin $codes -and $timer.Elapsed.TotalSeconds -lt 8)
    $codes = $codes -join ','
    Assert-SmokeResult ($history.totalCount -eq 3 -and $codes -eq 'PANEL-A,PANEL-B,PANEL-C') '模拟采码、全局去重或历史查询异常'
    $snapshot = Invoke-SmokeApi 'devices/SMOKE01'
    Assert-SmokeResult ($snapshot.todayOkCount -eq 3 -and $snapshot.todayNoReadCount -eq 0 -and $snapshot.lastBarcode -eq 'PANEL-C') '空载报文影响设备统计'
    $replay = Invoke-SmokeApi 'database/replay-fallback' POST
    Assert-SmokeResult ($replay.sqliteRemaining -eq 0 -and $replay.sqlServerRemaining -eq 0) '补传后存在异常积压'
    [pscustomobject]@{
        Result = 'PASS'; ColdStartToHealthMs = $coldStartMs; RestartToHealthMs = $startupMs
        WorkingSetMb = $health.workingSetMb; ManagedHeapMb = $health.managedHeapMb
        Sent = 1004; IdleFrames = 1000; RecordedNoRead = $snapshot.todayNoReadCount
        Stored = $history.totalCount; SqlServerEnabled = $loaded.sqlServerEnabled
    }
} finally {
    if ($null -ne $reader) { $reader.Dispose() }
    $listener.Stop()
    Stop-SmokeHost
    $path = (Resolve-Path -LiteralPath $work.FullName).ProviderPath
    if ($path -eq $work.FullName -and $work.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and $work.Name -like 'ReaderCollector-Smoke-*') {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
