$ErrorActionPreference = "Stop"

# 直接用官方 runtime 镜像跑，不构建自有镜像：
# 项目没有额外的系统依赖（SQLite 用 e_sqlite3 原生库，随 publish 的 runtimes/ 一起带上），
# 只有在需要额外安装系统包时才值得写 Dockerfile。
$ImageName = "mcr.microsoft.com/dotnet/aspnet:10.0"
$ContainerName = "copilot-auto-byok"
$HostPort = 15959
$ProjectRoot = (Resolve-Path (Join-Path $PSScriptRoot ".")).Path
$PublishDir = Join-Path $ProjectRoot "publish"

# 1) 确保 WSL 中的 docker 可用
$null = wsl -e sh -c "command -v docker >/dev/null 2>&1"
if ($LASTEXITCODE -ne 0) {
    Write-Host "未检测到 WSL 中的 docker，请先安装（例如：sudo apt-get update && sudo apt-get install -y docker.io && sudo usermod -aG docker $env:USERNAME）" -ForegroundColor Red
    exit 1
}

# 2) 发布 Release（框架依赖，产物与平台无关，容器内用官方镜像的 dotnet 运行）
Write-Host "发布 Release 到 publish ..." -ForegroundColor Cyan
dotnet publish (Join-Path $ProjectRoot "src/CopilotAutoBYOK/copilot-auto-byok.csproj") -c Release -o $PublishDir --self-contained false
if ($LASTEXITCODE -ne 0) {
    Write-Host "发布失败" -ForegroundColor Red
    exit $LASTEXITCODE
}

# 3) 将 Windows 路径转换为 WSL 路径
$wslProjectRoot = wsl wslpath -u ($ProjectRoot -replace '\\', '/')
$wslPublishDir = wsl wslpath -u ($PublishDir -replace '\\', '/')
Write-Host "WSL 项目路径: $wslProjectRoot" -ForegroundColor Cyan

# 4) 清理同名旧容器（若存在）
$existing = wsl docker ps -aq -f name=$ContainerName
if ($existing) {
    Write-Host "移除旧容器: $ContainerName" -ForegroundColor Yellow
    wsl docker rm -f $ContainerName | Out-Null
}

# 确保 copilot-auto-byok 目录存在（SQLite 数据库持久化）
$volumeDir = Join-Path $ProjectRoot "copilot-auto-byok"
if (-not (Test-Path $volumeDir)) {
    New-Item -ItemType Directory -Path $volumeDir | Out-Null
}
$wslVolumeDir = wsl wslpath -u ($volumeDir -replace '\\', '/')

# 5) 运行容器：publish 挂到 /app，数据库单独挂 /app/Data
#    程序按“当前工作目录/Data/app.db”找库，所以工作目录固定为 /app。
Write-Host "启动容器: $ContainerName (host port $HostPort -> container 15959)" -ForegroundColor Cyan
Write-Host "镜像: $ImageName" -ForegroundColor Cyan
Write-Host "程序目录映射: $PublishDir -> /app" -ForegroundColor Cyan
Write-Host "SQLite 数据库映射: $volumeDir -> /app/Data" -ForegroundColor Cyan
wsl docker run -d --name $ContainerName -p ${HostPort}:15959 -w /app `
    -v "${wslPublishDir}:/app" `
    -v "${wslVolumeDir}:/app/Data" `
    -e ASPNETCORE_ENVIRONMENT=Production `
    -e DOTNET_EnableDiagnostics=0 `
    --restart unless-stopped `
    $ImageName copilot-auto-byok.dll
if ($LASTEXITCODE -ne 0) {
    Write-Host "容器启动失败" -ForegroundColor Red
    exit $LASTEXITCODE
}

Write-Host ""
Write-Host "✅ 已成功安装并运行到本地 WSL Docker" -ForegroundColor Green
Write-Host "   访问地址: http://localhost:$HostPort" -ForegroundColor Green
Write-Host "   查看日志: wsl docker logs -f $ContainerName" -ForegroundColor Gray
Write-Host "   停止容器: wsl docker stop $ContainerName" -ForegroundColor Gray
Write-Host "   重启容器: wsl docker start $ContainerName" -ForegroundColor Gray
Write-Host "   删除容器: wsl docker rm -f $ContainerName" -ForegroundColor Gray
