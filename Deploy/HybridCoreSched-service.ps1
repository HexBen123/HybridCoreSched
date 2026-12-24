# HybridCoreSched 服务的安装与卸载，由“安装服务.bat”“卸载服务.bat”调用，需要管理员权限：
#   安装：powershell -NoProfile -ExecutionPolicy Bypass -File HybridCoreSched-service.ps1
#   卸载：powershell -NoProfile -ExecutionPolicy Bypass -File HybridCoreSched-service.ps1 -Uninstall
# 提示文字都在这里输出，两个 bat 只含 ASCII 字符：cmd 读含中文的 UTF-8 批处理时，即使先 chcp 65001 也会算错下一行的位置，
# 把半行当命令执行（显示“'。之后改' is not recognized…”这类错误）。本文件存为带 BOM 的 UTF-8，PowerShell 5.1 才按 UTF-8 读。
param([switch]$Uninstall)

$service = 'HybridCoreSched'

if ($Uninstall) {
    Write-Host '正在卸载大小核调度服务...'
    Write-Host ''
    # 1. 停止服务
    net stop $service
    # 2. 删除服务
    sc.exe delete $service
    Write-Host ''
    Write-Host '服务卸载完成！'
    exit
}

Write-Host '正在安装大小核调度服务...'
Write-Host ''

# 1. 停止服务（如果已存在）
net stop $service 2>&1 | Out-Null

# 2. 删除旧服务（如果已存在）
sc.exe delete $service 2>&1 | Out-Null

# 3. 2.29 及以前的服务名是 IntlThrdPerfSchd：还装着就停掉并删除，否则新旧两个调度器会同时改线程的放置。
#    新目录里还没有配置时，沿用旧目录里的 IntlThrdSchd.ini（说明文字里的旧文件名一并换成新的）
$oldService = 'IntlThrdPerfSchd'
$oldExe = (Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$oldService" -ErrorAction SilentlyContinue).ImagePath
if ($oldExe) {
    net stop $oldService 2>&1 | Out-Null
    sc.exe delete $oldService 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0) {
        Write-Host ('已停止并删除旧版服务 {0}' -f $oldService)
    } else {
        Write-Host ('警告：旧版服务 {0} 没有删掉（错误 {1}），请确认以管理员身份运行' -f $oldService, $LASTEXITCODE)
    }
    $oldConfig = Join-Path (Split-Path $oldExe) 'IntlThrdSchd.ini'
    $config = Join-Path $PSScriptRoot 'HybridCoreSched.ini'
    if ((Test-Path -LiteralPath $oldConfig) -and -not (Test-Path -LiteralPath $config)) {
        (Get-Content -LiteralPath $oldConfig -Raw -Encoding UTF8).Replace('IntlThrdSchd', 'HybridCoreSched') |
            Set-Content -LiteralPath $config -Encoding UTF8 -NoNewline
        Write-Host ('已沿用旧版的设置：{0}' -f $oldConfig)
    }
    Write-Host ''
}

# 4. 安装目录只允许管理员与 SYSTEM 修改：服务以 LocalSystem 运行这里的程序，普通用户能改这里就能借服务提权
#    （非系统盘根目录下新建的文件夹默认普通用户也能修改）。之后改 HybridCoreSched.ini 要用管理员身份打开编辑器
icacls $PSScriptRoot /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' | Out-Null
if ($LASTEXITCODE -ne 0) {
    Write-Host '警告：设置安装目录权限失败，请确认以管理员身份运行'
}

# 5. 创建新服务（LocalSystem 权限，开机自启）
sc.exe create $service binPath= (Join-Path $PSScriptRoot 'HybridCoreSched.exe') start= auto obj= LocalSystem

# 6. 设置服务描述
sc.exe description $service '大小核调度：小核优先、缓存感知，按负载把线程放到 P 核或小核'

Write-Host ''
Write-Host '服务安装完成！安装目录已设为只有管理员能修改，以后改 HybridCoreSched.ini 请用管理员身份打开编辑器。'
