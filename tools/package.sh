#!/bin/zsh
# 构建 Release 并打包 dist/HybridCoreSched.zip，同时把包内文件同步到 dist/HybridCoreSched/。
# 包内容：HybridCoreSched.exe 与 HybridCoreSched.exe.config（构建输出）、Deploy/（WinRing0 及其许可证、安装/卸载服务脚本）、
# PowerSettings/（电源设置注册表与导入锁定脚本，由 tools/power-reg/gen.py 生成）、LICENSE（包里叫 LICENSE.txt，在 Windows 上双击就能打开）。
# 需要 .NET SDK（dotnet）与 python3。可选环境变量：
#   BUILD_DIR       中间文件与构建输出（默认 $TMPDIR/HybridCoreSched-build），每次打包用一个新的暂存目录
#   NUGET_PACKAGES  NuGet 包缓存（默认 ~/.nuget/packages），需要 microsoft.netframework.referenceassemblies.net48
#   RESTORE_CONFIG  还原用的 nuget.config（离线构建时给一个清空了包源的配置，只用 NUGET_PACKAGES 里已有的包）
set -e
REPO="${0:A:h:h}"
BUILD="${BUILD_DIR:-${TMPDIR:-/tmp}/HybridCoreSched-build}"
OUT="$BUILD/out/"
STAGE="$BUILD/stage-$(date +%Y%m%d-%H%M%S)/HybridCoreSched"
DIST="$REPO/dist"

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1

args=(-c Release -nodeReuse:false --disable-build-servers -v:m -clp:NoSummary
  -p:BaseIntermediateOutputPath="$BUILD/obj/"
  -p:OutputPath="$OUT"
  '-p:DefaultItemExcludes="bin/**;obj/**;dist/**;legacy/**;tools/**"'
  "-p:AssemblySearchPaths=\"{CandidateAssemblyFiles};{HintPathFromItem};{TargetFrameworkDirectory};{RawFileName}\"")
if [[ -n "$RESTORE_CONFIG" ]]; then
  args+=(-p:RestoreConfigFile="$RESTORE_CONFIG")
fi

mkdir -p "$BUILD"
cd "$REPO"
if ! dotnet build HybridCoreSched.csproj "${args[@]}" > "$BUILD/build.log" 2>&1; then
  sed -E "s#${REPO}/##g" "$BUILD/build.log" | grep -E ': (error|warning) ' | sort -u
  echo "构建失败，完整日志：$BUILD/build.log"
  exit 1
fi
sed -E "s#${REPO}/##g" "$BUILD/build.log" | grep -E ': (error|warning) ' | sort -u || true

mkdir -p "$STAGE"
cp -p "$OUT/HybridCoreSched.exe" "$OUT/HybridCoreSched.exe.config" "$STAGE/"
cp -p "$REPO/Deploy/"* "$STAGE/"
cp -p "$REPO/PowerSettings/"* "$STAGE/"
cp -p "$REPO/LICENSE" "$STAGE/LICENSE.txt"

mkdir -p "$DIST"
python3 - "$DIST/HybridCoreSched.zip" "${STAGE:h}" <<'PY'
import os, sys, zipfile
target, root = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED) as z:
    for folder, dirs, files in os.walk(os.path.join(root, "HybridCoreSched")):
        for name in sorted(files):
            if name == ".DS_Store":
                continue
            path = os.path.join(folder, name)
            z.write(path, os.path.relpath(path, root))
with zipfile.ZipFile(target) as z:
    for info in z.infolist():
        print(f"{info.file_size:>10}  {info.filename}")
PY

mkdir -p "$DIST/HybridCoreSched"
cp -p "$STAGE"/* "$DIST/HybridCoreSched/"
echo "已生成 $DIST/HybridCoreSched.zip（暂存目录 $STAGE）"
