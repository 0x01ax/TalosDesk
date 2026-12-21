#!/bin/sh
# Talos Desk Linux 本机构建脚本(在 Linux 机器上直接执行)。
#
#   ./tools/build-linux.sh                 出 linux-x64 自包含目录 + tar.gz
#   ./tools/build-linux.sh --arch arm64    出 linux-arm64
#   ./tools/build-linux.sh --no-zip        只组装目录,不打 tar.gz
#   ./tools/build-linux.sh --version 1.2.0 指定版本号(缺省读 tools/VERSION.txt)
#
# 产物结构与 Windows 交叉发布工具 tools/build-linux.ps1 完全一致:
# artifacts/TalosDesk-<version>-linux-<arch>/ 与同名 .tar.gz。
set -eu

# 本机还原 NuGet 的已知环境变量(与 Windows 交叉发布脚本一致)。
NO_PROXY='api.nuget.org,.nuget.org'; export NO_PROXY
no_proxy='api.nuget.org,.nuget.org'; export no_proxy
NUGET_CERT_REVOCATION_MODE=offline; export NUGET_CERT_REVOCATION_MODE
DOTNET_NUGET_SIGNATURE_VERIFICATION=false; export DOTNET_NUGET_SIGNATURE_VERIFICATION

ARCH=x64
VERSION=''
NO_ZIP=0

while [ $# -gt 0 ]; do
    case "$1" in
        --arch)
            [ $# -ge 2 ] || { echo "用法: $0 [--arch x64|arm64] [--version x.y.z] [--no-zip]" >&2; exit 2; }
            ARCH=$2
            shift 2
            ;;
        --arch=*)
            ARCH=${1#--arch=}
            shift
            ;;
        --version)
            [ $# -ge 2 ] || { echo "用法: $0 [--arch x64|arm64] [--version x.y.z] [--no-zip]" >&2; exit 2; }
            VERSION=$2
            shift 2
            ;;
        --version=*)
            VERSION=${1#--version=}
            shift
            ;;
        --no-zip)
            NO_ZIP=1
            shift
            ;;
        -h|--help)
            sed -n '2,11p' "$0" | sed 's/^# \{0,1\}//'
            exit 0
            ;;
        *)
            echo "不认识的参数: $1" >&2
            exit 2
            ;;
    esac
done

case "$ARCH" in
    x64) RID=linux-x64 ;;
    arm64|aarch64) ARCH=arm64; RID=linux-arm64 ;;
    *) echo "架构只支持 x64 / arm64: $ARCH" >&2; exit 2 ;;
esac

DESK=$(cd "$(dirname "$0")/.." && pwd)
if [ -z "$VERSION" ] && [ -f "$DESK/tools/VERSION.txt" ]; then
    VERSION=$(tr -d ' \r\n' < "$DESK/tools/VERSION.txt")
fi
[ -n "$VERSION" ] || { echo "缺少版本号:tools/VERSION.txt 不存在,也没有传 --version" >&2; exit 2; }
case "$VERSION" in
    *[!0-9.]*|'') echo "版本号格式不对: '$VERSION'(应为三段数字,例如 1.1.65)" >&2; exit 2 ;;
esac

NAME="TalosDesk-$VERSION-linux-$ARCH"
ARTIFACTS="$DESK/artifacts"
PUBLISH="$ARTIFACTS/publish-$RID"
OUT="$ARTIFACTS/$NAME"
TARBALL="$ARTIFACTS/$NAME.tar.gz"
APP_PROJECT="$DESK/TalosDesk.Avalonia/TalosDesk.Avalonia.csproj"

echo "== 发布 $VERSION ($RID)"
rm -rf "$PUBLISH"

dotnet publish "$APP_PROJECT" -c Release -r "$RID" --self-contained true \
    -p:Version="$VERSION" \
    -p:IncludeSourceRevisionInInformationalVersion=false \
    -p:DebugType=None \
    -p:DebugSymbols=false \
    -o "$PUBLISH" --nologo

echo "== 组装 $NAME"
rm -rf "$OUT"
mkdir -p "$OUT"
cp -R "$PUBLISH"/. "$OUT"/
find "$OUT" -name '*.pdb' -delete 2>/dev/null || true

# apphost 改名 TalosDesk(内部目标程序集名是编译时烙进去的,改文件名照常启动)。
[ -f "$OUT/TalosDesk.Avalonia" ] || { echo "发布目录里找不到 apphost: $OUT/TalosDesk.Avalonia" >&2; exit 1; }
mv "$OUT/TalosDesk.Avalonia" "$OUT/TalosDesk"
rm -f "$OUT/TalosDesk.ico"

# ---- 图标:从 ico 取最大的内嵌 PNG 帧(纯 POSIX 工具,不依赖 python) ----
ICO="$DESK/Assets/TalosDesk.ico"
PNG="$OUT/TalosDesk.png"
ico_u8()  { od -An -tu1 -j "$2" -N 1 "$ICO" | tr -d ' \n'; }
ico_u16() { od -An -tu2 -j "$2" -N 2 "$ICO" | tr -d ' \n'; }
ico_u32() { od -An -tu4 -j "$2" -N 4 "$ICO" | tr -d ' \n'; }

ICO_COUNT=$(ico_u16 4)
BEST_W=-1
BEST_OFF=0
BEST_LEN=0
i=0
while [ "$i" -lt "$ICO_COUNT" ]; do
    entry=$((6 + i * 16))
    w=$(ico_u8 "$entry")
    [ "$w" -eq 0 ] && w=256
    len=$(ico_u32 $((entry + 8)))
    off=$(ico_u32 $((entry + 12)))
    sig=$(od -An -tx1 -j "$off" -N 4 "$ICO" | tr -d ' \n')
    if [ "$sig" = "89504e47" ] && [ "$w" -gt "$BEST_W" ]; then
        BEST_W=$w
        BEST_OFF=$off
        BEST_LEN=$len
    fi
    i=$((i + 1))
done
[ "$BEST_W" -gt 0 ] || { echo "Assets/TalosDesk.ico 里没有内嵌 PNG 帧,无法生成 Linux 图标" >&2; exit 1; }
dd if="$ICO" of="$PNG" bs=1 skip="$BEST_OFF" count="$BEST_LEN" 2>/dev/null
echo "图标: 取 ${BEST_W}x${BEST_W} 帧 -> TalosDesk.png ($BEST_LEN 字节)"

# ---- 桌面入口模板与安装脚本 ----
cat > "$OUT/TalosDesk.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=TalosDesk
Name[zh_CN]=Talos Desk
Comment=SSH / SFTP / Telnet / 串口 / VNC / RDP 与隧道管理
Comment[zh_CN]=远程连接与终端工作台
Exec=@INSTALL_DIR@/TalosDesk
Icon=@INSTALL_DIR@/TalosDesk.png
Terminal=false
Categories=Network;Development;Utility;
StartupNotify=true
EOF

cat > "$OUT/install.sh" <<'EOF'
#!/bin/sh
# TalosDesk Linux 安装脚本(不需要 root)。
#
# 用法:在解压出来的目录里执行 sh install.sh
# 会把程序复制到 $XDG_DATA_HOME/talosdesk(缺省 ~/.local/share/talosdesk),
# 写桌面入口 ~/.local/share/applications/talosdesk.desktop,
# 并在 ~/.local/bin/talosdesk 建软链。
set -eu

HERE=$(cd "$(dirname "$0")" && pwd)
DATA_HOME=${XDG_DATA_HOME:-$HOME/.local/share}
DEST="$DATA_HOME/talosdesk"
APPS="$DATA_HOME/applications"
BIN="$HOME/.local/bin"

# 旧版本还在跑时覆盖可执行体会 Text file busy,先拦下来。
if pgrep -x TalosDesk >/dev/null 2>&1; then
    echo "TalosDesk 正在运行,请先退出后再安装。" >&2
    exit 1
fi

echo "安装到 $DEST"
mkdir -p "$APPS" "$BIN"

# 从目标目录里重复安装时不要自己拷自己。
# 覆盖安装时先清空安装目录:1.1.79 及以前是多文件目录(200+ 个 dll/so),
# 旧文件不清会在单文件版目录里残留;用户数据在 ~/.local/share/TalosDesk,不在这里。
if [ "$HERE" != "$DEST" ]; then
    rm -rf "$DEST"
    mkdir -p "$DEST"
    cp -R "$HERE"/. "$DEST"/
fi
chmod +x "$DEST/TalosDesk" "$DEST/install.sh"

sed "s|@INSTALL_DIR@|$DEST|g" "$DEST/TalosDesk.desktop" > "$APPS/talosdesk.desktop"
ln -sf "$DEST/TalosDesk" "$BIN/talosdesk"

echo "完成:在应用菜单里找 TalosDesk,或在终端执行 talosdesk(需 ~/.local/bin 在 PATH 里)。"
EOF

chmod +x "$OUT/TalosDesk" "$OUT/install.sh"

# ---- 产物完整性校验 ----
# Linux 发布在 csproj 里开了 PublishTrimmed(partial) + PublishSingleFile:
# 目录里应该只有 4 个文件,散件 *.dll / *.so 一个都不应该有。
MISSING=''
for f in TalosDesk TalosDesk.desktop TalosDesk.png install.sh; do
    [ -f "$OUT/$f" ] || MISSING="$MISSING $f"
done
if [ -n "$MISSING" ]; then
    echo "发布目录缺文件:$MISSING" >&2
    exit 1
fi
SINGLE_SIZE=$(wc -c < "$OUT/TalosDesk" | tr -d ' ')
if [ "$SINGLE_SIZE" -lt 20971520 ]; then
    echo "TalosDesk 只有 $SINGLE_SIZE 字节,单文件发布可能没生效" >&2
    exit 1
fi
LOOSE=$(find "$OUT" -type f \( -name '*.dll' -o -name '*.so' -o -name '*.so.*' \) | head -n 5)
if [ -n "$LOOSE" ]; then
    echo "单文件发布失效:目录里出现了散件:" >&2
    echo "$LOOSE" >&2
    exit 1
fi
if [ -f "$OUT/TalosDesk.Platform.Windows.dll" ]; then
    echo "Linux 发布目录里混进了 Windows 平台程序集" >&2
    exit 1
fi
echo "校验通过: 4 个清单文件齐全,单文件 $((SINGLE_SIZE / 1048576)) MB,无散件"

if [ "$NO_ZIP" -eq 1 ]; then
    echo "== 跳过压缩(--no-zip)"
    echo "完成: $OUT"
    exit 0
fi

echo "== 压缩 $NAME.tar.gz"
rm -f "$TARBALL"
tar -czf "$TARBALL" -C "$ARTIFACTS" "$NAME"
echo "完成: $TARBALL ($(du -h "$TARBALL" | cut -f1))"
echo "目录: $OUT"
