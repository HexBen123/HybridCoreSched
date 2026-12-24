# 生成 PowerSettings/ 下的 HybridCoreSched-power.reg、HybridCoreSched-power.ps1 与两个 bat：
#   python3 tools/power-reg/gen.py [输出目录，默认 PowerSettings]
# 取值来自 desired.py；第一部分（设置定义）从输出目录里现有的 HybridCoreSched-power.reg 原样取出（最初取自电脑 A 的导出）。
import sys, os
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
from regparse import load
from desired import SUB, S, T, P, desired
out = sys.argv[1] if len(sys.argv) > 1 else os.path.join(os.path.dirname(os.path.dirname(HERE)), 'PowerSettings')
keys = load(os.path.join(out, 'HybridCoreSched-power.reg'), 'utf-16')
HK = 'HKEY_LOCAL_MACHINE\\'
PS = 'SYSTEM\\CurrentControlSet\\Control\\Power\\PowerSettings\\' + SUB
US = 'SYSTEM\\CurrentControlSet\\Control\\Power\\User\\PowerSchemes\\'
ORDER = ['SCHEDPOLICY', 'SHORTSCHEDPOLICY', 'HETEROPOLICY', 'SMTUNPARKPOLICY', 'PERFAUTONOMOUS', 'CPMINCORES', 'CPMINCORES1']
LEVEL_ORDER = ['SCHEDPOLICY', 'SHORTSCHEDPOLICY', 'PERFEPP', 'PERFEPP1', 'PROCFREQMAX', 'PROCFREQMAX1']
TORDER = ['Balanced', 'OV_MAX', 'OV_MIN']
TNAME = {'Balanced': '平衡计划', 'OV_MAX': '最佳性能', 'OV_MIN': '最佳能效'}
PORDER = ['Medium', 'Low', 'Utility', 'Eco', 'Media']
d = desired()
lines = ['Windows Registry Editor Version 5.00', '',
         '; HybridCoreSched 电源设置：调度器需要的 11 个处理器设置（SCHEDPOLICY、SHORTSCHEDPOLICY、HETEROPOLICY、SMTUNPARKPOLICY、',
         '; PERFAUTONOMOUS、CPMINCORES、CPMINCORES1，以及只写给平衡计划后台级别的 PERFEPP、PERFEPP1、PROCFREQMAX、PROCFREQMAX1）；',
         '; 只改这些项，其它处理器设置保持本机原样。调度器本身不写电源计划，',
         '; 只在启动时与之后定期读取核对，与这里不一致时写日志。',
         '; 用“导入并锁定电源设置.bat”导入：导入后第二至四部分的项被锁定，其它程序（包括经系统电源服务改写的）不能再修改；',
         '; 要改回或卸载时先运行“解锁电源设置.bat”。',
         '; 不写“更好的性能”电源模式（覆盖方案 3af9b8d9）：Windows 11 只有最佳能效、平衡、最佳性能三个电源模式，这个旧覆盖方案上有取值时',
         '; 设置里的电源模式会变成“推荐 / 更好的性能 / 最佳性能”，最佳能效从列表里消失；导入时会清掉旧版写在它上面的取值。',
         '',
         '; 一、前 7 个设置的定义（Windows 原有定义，取自电脑 A；旧版安装步骤删掉处理器子组后靠这里补回）', '']
root = HK + PS
for k, v in keys.items():
    if k == root or any(k == root + '\\' + S[n] or (k.startswith(root + '\\' + S[n] + '\\') and k[len(root) + 38:].isdigit()) for n in ORDER):
        lines.append('[' + k + ']')
        lines += ['%s=%s' % (n, x) for n, x in v.items()]
        lines.append('')
lock = []
def emit(path, values):
    lines.append('[' + HK + path + ']')
    lines.extend('"%s"=dword:%08x' % (n, x) for n, x in values)
    lines.append('')
    lock.append(path)
lines += ['; 二、平衡计划与最佳性能、最佳能效两个电源模式本身的取值：用户层（电源 API 写入、优先级最高的一层）',
          ';   平衡：前台自动(5)，其余 QoS 首选小核(4)；交流时异类策略 0、不停放（CPMINCORES 100、P 核停放下限 100）；电池时异类策略 4、P 核停放下限 0',
          ';   最佳性能：前台首选 P 核(2)；异类策略 0；交流时不停放；交流时 P 核停放下限 100',
          ';   最佳能效：前台首选小核(4)；异类策略 4；P 核停放下限 0',
          ';   异类策略（HETEROPOLICY）还决定网卡、磁盘、USB 等设备的中断派给哪类核心：0 派给 P 核，4 派给编号最大的小核', '']
for t in TORDER:
    lines.append('; ' + TNAME[t])
    for n in ORDER:
        vals = [(side + 'SettingIndex', d[(t, None, n, side)]) for side in ('AC', 'DC') if (t, None, n, side) in d]
        if vals:
            emit(US + T[t] + '\\' + SUB + '\\' + S[n], vals)
lines += ['; 三、两个电源模式在 PowerSettings 里的取值：Override 层（powercfg 写入的一层；用户层被清掉时由这一层生效）', '']
for t in TORDER[1:]:
    lines.append('; ' + TNAME[t])
    for n in ORDER:
        vals = [('Override' + side + 'SettingIndex', d[(t, None, n, side)]) for side in ('AC', 'DC') if (t, None, n, side) in d]
        if vals:
            emit(PS + '\\' + S[n] + '\\DefaultPowerSchemeValues\\' + T[t], vals)
lines += ['; 四、各 QoS 级别（profile）的取值：Override 层（powercfg /setacprofileindex 写入的一层）',
          ';   Medium=EntryLevelPerf  Low=Background  Utility  Eco=EcoQoS  Media=Multimedia；最佳能效下 EcoQoS 只用小核(3)，其余都是首选小核(4)',
          ';   平衡计划交流时 Medium、Low、Utility 的能效偏好（PERFEPP 小核、PERFEPP1 P 核）为 33，与前台相同；最高频率（PROCFREQMAX、PROCFREQMAX1）为 0，不限', '']
for t in TORDER:
    lines.append('; ' + TNAME[t])
    for n in LEVEL_ORDER:
        for p in PORDER:
            vals = [('Override' + side + 'SettingIndex', d[(t, p, n, side)]) for side in ('AC', 'DC') if (t, p, n, side) in d]
            if vals:
                emit(PS + '\\' + S[n] + '\\' + P[p] + '\\' + T[t], vals)
with open(os.path.join(out, 'HybridCoreSched-power.reg'), 'w', encoding='utf-16', newline='\r\n') as f:
    f.write('\n'.join(lines) + '\n')
keylist = ',\n'.join("    '%s'" % k for k in lock)
ps1 = r'''# HybridCoreSched 电源设置：导入调度器需要的处理器电源设置（HybridCoreSched-power.reg），再把这些项锁定，
# 防止其它程序（包括经系统电源服务改写的）修改。需要管理员权限。
#   导入并锁定：powershell -NoProfile -ExecutionPolicy Bypass -File HybridCoreSched-power.ps1
#   解锁：      powershell -NoProfile -ExecutionPolicy Bypass -File HybridCoreSched-power.ps1 -Unlock
# 电源计划的用户层（User\PowerSchemes）只有 SYSTEM 能写、能改权限，管理员只能读，所以导入与加锁/解锁由一个临时计划任务
# 以 SYSTEM 身份运行本脚本（-AsSystem）完成，结果经同目录的 HybridCoreSched-power.log 传回，任务用完即删除。
# 当前是平衡计划时，导入后重新激活它：改了正在使用的计划，要重新激活才会生效，不用重启。
# 导入时先清掉旧版写在“更好的性能”电源模式（覆盖方案 3af9b8d9）上的取值：Windows 11 只有最佳能效、平衡、最佳性能三个电源模式，
# 这个旧覆盖方案上有取值时，设置里的电源模式会变成“推荐 / 更好的性能 / 最佳性能”，最佳能效从列表里消失。
param([switch]$Unlock, [switch]$AsSystem)

# 锁定的项（HKLM 下），与 HybridCoreSched-power.reg 第二、三、四部分写入取值的项一一对应
$keys = @(
KEYLIST
)

# 平衡计划
$balanced = '381b4222-f694-41f0-9685-ff5bb260df2e'

# 旧版写过取值、本版不再写的“更好的性能”覆盖方案
$legacyOverlay = '3af9b8d9-7c97-431d-ad78-34a8bfea439f'
$legacyUser = 'SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes\' + $legacyOverlay
$processorSettings = 'SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00'

# 拒绝所有人（含 SYSTEM，即系统电源服务）写入取值、新建子项与删除；读取不受影响，SYSTEM 仍可改回权限（解锁）
$everyone = New-Object Security.Principal.SecurityIdentifier('S-1-1-0')
$denyMask = [int]([Security.AccessControl.RegistryRights]'SetValue, CreateSubKey, Delete')

# 给一项加上（放在最前面）或去掉这条拒绝规则；该项不存在时返回 $false。
# 电源服务建的项（User\PowerSchemes 下）访问控制列表里显式与继承的规则交错、不是规范顺序，
# .NET 的 AddAccessRule 改不了，所以直接改原始列表，其余规则原样保留
function Set-KeyLock([string]$path, [bool]$lock) {
    $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($path,
        [Microsoft.Win32.RegistryKeyPermissionCheck]::ReadWriteSubTree,
        [Security.AccessControl.RegistryRights]'ReadPermissions, ChangePermissions')
    if ($null -eq $key) {
        return $false
    }
    try {
        $access = [Security.AccessControl.AccessControlSections]::Access
        $security = $key.GetAccessControl($access)
        $raw = New-Object Security.AccessControl.RawSecurityDescriptor($security.GetSecurityDescriptorSddlForm($access))
        $dacl = $raw.DiscretionaryAcl
        for ($i = $dacl.Count - 1; $i -ge 0; $i--) {
            $ace = $dacl[$i]
            if ($ace -is [Security.AccessControl.CommonAce] -and -not $ace.IsInherited -and
                $ace.AceQualifier -eq [Security.AccessControl.AceQualifier]::AccessDenied -and
                $ace.SecurityIdentifier -eq $everyone -and $ace.AccessMask -eq $denyMask) {
                $dacl.RemoveAce($i)
            }
        }
        if ($lock) {
            $dacl.InsertAce(0, (New-Object Security.AccessControl.CommonAce([Security.AccessControl.AceFlags]::None,
                [Security.AccessControl.AceQualifier]::AccessDenied, $denyMask, $everyone, $false, $null)))
        }
        $security.SetSecurityDescriptorSddlForm($raw.GetSddlForm($access), $access)
        $key.SetAccessControl($security)
    } finally {
        $key.Close()
    }
    return $true
}

# 对全部项（默认 $keys）加锁或解锁，返回 处理成功数 / 不存在 / 失败
function Set-AllLocks([bool]$lock, [string[]]$paths = $keys) {
    $done = 0
    $missing = @()
    $failed = @()
    foreach ($path in $paths) {
        try {
            if (Set-KeyLock $path $lock) {
                $done++
            } else {
                $missing += $path
            }
        } catch {
            $failed += $path + '：' + $_.Exception.Message
        }
    }
    return @{ Done = $done; Missing = $missing; Failed = $failed }
}

# 旧版在“更好的性能”上写过取值的项（HKLM 下的路径）：用户层是该覆盖方案下的全部子项（覆盖方案本身是 Windows 登记的，保留），
# Override 层是处理器设置下以该 GUID 命名的项（各设置的 DefaultPowerSchemeValues 下与各 QoS 级别下）
function Get-LegacyKeys {
    $items = @(Get-ChildItem -LiteralPath ('HKLM:\' + $legacyUser) -Recurse -ErrorAction SilentlyContinue)
    $items += @(Get-ChildItem -LiteralPath ('HKLM:\' + $processorSettings) -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.PSChildName -eq $legacyOverlay })
    return @($items | ForEach-Object { $_.Name.Substring('HKEY_LOCAL_MACHINE\'.Length) })
}

# 解锁并清掉旧版写在“更好的性能”上的取值：用户层删 AC/DCSettingIndex，Override 层只删 Override 取值（Windows 与厂商的默认值保留），
# 删完变空的项一并删掉（先处理深的项）。返回 清掉取值的项数 / 失败
function Clear-LegacyOverlay {
    $cleared = 0
    $failed = @()
    $paths = @(Get-LegacyKeys)
    foreach ($path in $paths) {
        try {
            [void](Set-KeyLock $path $false)
        } catch {
            $failed += $path + '：' + $_.Exception.Message
        }
    }
    foreach ($path in @($paths | Sort-Object Length -Descending)) {
        try {
            $names = if ($path.StartsWith($legacyUser + '\', [StringComparison]::OrdinalIgnoreCase)) { 'ACSettingIndex', 'DCSettingIndex' } else { 'OverrideACSettingIndex', 'OverrideDCSettingIndex' }
            $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($path, $true)
            if ($null -eq $key) {
                continue
            }
            try {
                $removed = $false
                foreach ($name in $key.GetValueNames()) {
                    if ($names -contains $name) {
                        $key.DeleteValue($name)
                        $removed = $true
                    }
                }
                $empty = $key.ValueCount -eq 0 -and $key.SubKeyCount -eq 0
            } finally {
                $key.Close()
            }
            if ($removed) {
                $cleared++
            }
            if ($empty) {
                $cut = $path.LastIndexOf('\')
                $parent = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($path.Substring(0, $cut), $true)
                try {
                    $parent.DeleteSubKey($path.Substring($cut + 1))
                } finally {
                    $parent.Close()
                }
            }
        } catch {
            $failed += $path + '：' + $_.Exception.Message
        }
    }
    return @{ Cleared = $cleared; Failed = $failed }
}

$logPath = Join-Path $PSScriptRoot 'HybridCoreSched-power.log'

if ($AsSystem) {
    $lines = @()
    $result = $null
    if ($Unlock) {
        # 旧版锁定过的“更好的性能”上的项不在 $keys 里，一并解锁
        $all = @($keys) + @(Get-LegacyKeys)
        $result = Set-AllLocks $false $all
        $lines += ('已解锁 {0}/{1} 项。' -f $result.Done, $all.Count)
    } else {
        # 先去掉上次的锁，导入时才能写入
        [void](Set-AllLocks $false)
        $legacy = Clear-LegacyOverlay
        if ($legacy.Cleared -gt 0) {
            $lines += ('已清掉旧版写在“更好的性能”上的 {0} 项取值。' -f $legacy.Cleared)
        }
        foreach ($line in $legacy.Failed) {
            $lines += ('  清除失败：' + $line)
        }
        $output = & reg.exe import (Join-Path $PSScriptRoot 'HybridCoreSched-power.reg') 2>&1
        if ($LASTEXITCODE -ne 0) {
            $lines += ('导入失败：' + ($output -join ' '))
            # 导入前解开的锁重新加上，原有的项不因这次失败变成可改写
            $relock = Set-AllLocks $true
            $lines += ('已重新锁定原有的 {0}/{1} 项。' -f $relock.Done, $keys.Count)
            foreach ($line in $relock.Failed) {
                $lines += ('  失败：' + $line)
            }
        } else {
            $result = Set-AllLocks $true
            $lines += ('已导入并锁定 {0}/{1} 项。' -f $result.Done, $keys.Count)
        }
    }
    if ($null -ne $result) {
        foreach ($path in $result.Missing) {
            $lines += ('  不存在：' + $path)
        }
        foreach ($line in $result.Failed) {
            $lines += ('  失败：' + $line)
        }
    }
    # 先写临时文件再改名，等待的一方看到文件时内容已经完整
    $temp = $logPath + '.tmp'
    Set-Content -LiteralPath $temp -Value $lines -Encoding UTF8
    Move-Item -LiteralPath $temp -Destination $logPath -Force
    exit 0
}

if ($Unlock) {
    Write-Host '正在解锁调度器的电源设置（需要管理员权限）...'
} else {
    Write-Host '正在导入并锁定调度器需要的电源设置（需要管理员权限）...'
}
Write-Host ''

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host '需要以管理员身份运行。'
    exit 1
}

# 导入会清掉“更好的性能”的取值，这个模式不再出现在设置里，所以当前正用着它时先让用户切回“推荐”
if (-not $Unlock) {
    $schemes = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes' -ErrorAction SilentlyContinue
    if ($schemes.ActiveOverlayAcPowerScheme -eq $legacyOverlay -or $schemes.ActiveOverlayDcPowerScheme -eq $legacyOverlay) {
        Write-Host '当前电源模式是“更好的性能”。请先在“设置 > 系统 > 电源和电池”里把电源模式改回“推荐”（接通电源和使用电池时都改），再运行。'
        exit 1
    }
}

Remove-Item -LiteralPath $logPath -ErrorAction SilentlyContinue
$taskName = 'HybridCoreSched-power'
$arguments = '-NoProfile -ExecutionPolicy Bypass -File "' + $PSCommandPath + '" -AsSystem'
if ($Unlock) {
    $arguments += ' -Unlock'
}
try {
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $arguments
    $taskPrincipal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    # 笔记本用电池时也要能运行
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 5)
    Register-ScheduledTask -TaskName $taskName -Action $action -Principal $taskPrincipal -Settings $settings -Force -ErrorAction Stop | Out-Null
    Start-ScheduledTask -TaskName $taskName -ErrorAction Stop
} catch {
    Write-Host ('创建或启动 SYSTEM 计划任务失败：' + $_.Exception.Message)
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    exit 1
}
$deadline = (Get-Date).AddMinutes(2)
while (-not (Test-Path -LiteralPath $logPath) -and (Get-Date) -lt $deadline) {
    Start-Sleep -Milliseconds 500
}
$taskResult = (Get-ScheduledTaskInfo -TaskName $taskName -ErrorAction SilentlyContinue).LastTaskResult
Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
if (-not (Test-Path -LiteralPath $logPath)) {
    Write-Host ('以 SYSTEM 身份执行超时，没有拿到结果（计划任务返回 {0}）。' -f $taskResult)
    exit 1
}
$log = @(Get-Content -LiteralPath $logPath -Encoding UTF8)
$log | ForEach-Object { Write-Host $_ }
Remove-Item -LiteralPath $logPath -ErrorAction SilentlyContinue
if (-not $Unlock -and ($log -match '已导入并锁定')) {
    if (((powercfg /getactivescheme) -join ' ') -match $balanced) {
        powercfg /setactive $balanced
        if ($LASTEXITCODE -eq 0) {
            Write-Host '已重新激活“平衡”计划，新的设置现在生效，不用重启。'
        } else {
            Write-Host ('重新激活“平衡”计划失败（powercfg 返回 {0}），新的设置要重启电脑后才生效。' -f $LASTEXITCODE)
        }
    } else {
        Write-Host '注意：当前电源计划不是“平衡”。这些设置只对平衡计划及其电源模式生效，请在控制面板里切换到平衡计划，切换后就生效。'
    }
    Write-Host '设置里的电源模式应为“最佳能效 / 平衡 / 最佳性能”。'
}
'''.replace('KEYLIST', keylist)
with open(os.path.join(out, 'HybridCoreSched-power.ps1'), 'w', encoding='utf-8-sig', newline='\r\n') as f:
    f.write(ps1)
# 两个 bat 只含 ASCII 字符（按 ascii 写出，混进中文会直接报错）：cmd 读含中文的 UTF-8 批处理时，即使先 chcp 65001
# 也会算错下一行的位置、把半行当命令执行；提示文字由 ps1 输出，暂停用 pause 自带的系统提示
bat = '''@echo off
rem Keep this file ASCII-only: cmd.exe misreads Chinese text in UTF-8 batch files even after chcp 65001.
rem The messages are printed by HybridCoreSched-power.ps1.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0HybridCoreSched-power.ps1"
echo.
pause
'''
with open(os.path.join(out, '导入并锁定电源设置.bat'), 'w', encoding='ascii', newline='\r\n') as f:
    f.write(bat)
with open(os.path.join(out, '解锁电源设置.bat'), 'w', encoding='ascii', newline='\r\n') as f:
    f.write(bat.replace('HybridCoreSched-power.ps1"', 'HybridCoreSched-power.ps1" -Unlock'))
print('locked keys', len(lock), 'reg lines', len(lines))
