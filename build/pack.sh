#!/bin/sh
# 生成发布包：artifacts/release/shinano-<版本>-<rid>.zip（Windows）或 .tar.gz（Linux/macOS）。
# 默认仅打包当前宿主机平台；传入参数可指定一个或多个 RID（用法：build/pack.sh [rid ...]）。
# 每个包自带运行时，只含目标平台的原生库；目录为 host/（宿主与工具）、monitor/、bundled-plugins/（插件包 zip）、scripts/。
# 需要 .NET SDK、Node.js、pnpm、zip 与 tar。版本号取自 Directory.Build.props。
# 发布打包会调用同级相对路径 ../nanocell（或 SHINANO_NANOCELL_DIR）自带的 scripts/build-ffi.mjs 与
# scripts/package-toolbox.mjs，并按目标平台整理 nanocell_ffi 动态库与 L2 wasm 资产到 host/；
# 跨平台打包时可优先复用 SHINANO_NANOCELL_FFI_DIR 或 ../nanocell/dist/ffi 中已构建的 nanocell-ffi SDK 产物，
# 插件包本身继续保持平台无关、不含 runtimes/。
# 可选环境变量：SHINANO_NANOCELL_DIR、SHINANO_NANOCELL_FFI_DIR、SHINANO_NANOCELL_LINUX_GLIBC（如 2.28）。
set -eu
repo=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
nanocell=${SHINANO_NANOCELL_DIR:-"$(dirname -- "$repo")/nanocell"}
nanocell_prebuilt_ffi=${SHINANO_NANOCELL_FFI_DIR:-""}
nanocell_linux_glibc=${SHINANO_NANOCELL_LINUX_GLIBC:-""}
release="$repo/artifacts/release"
work="$release/work"

detect_host_rid() {
    os=$(uname -s)
    arch=$(uname -m)
    case "$os" in
        Linux) os_id="linux" ;;
        Darwin) os_id="osx" ;;
        MINGW*|MSYS*|CYGWIN*) os_id="win" ;;
        *) os_id="unknown" ;;
    esac
    case "$arch" in
        x86_64|amd64) arch_id="x64" ;;
        aarch64|arm64) arch_id="arm64" ;;
        *) arch_id="$arch" ;;
    esac
    printf '%s-%s' "$os_id" "$arch_id"
}

host_rid=$(detect_host_rid)
runtimes=${*:-$host_rid}

find_staged_nanocell_lib() {
    search_root="$1"
    platform_tag="$2"
    lib_name="$3"
    found_lib=""
    if [ -n "$search_root" ] && [ -d "$search_root" ]; then
        for candidate in "$search_root"/nanocell-ffi-*-"$platform_tag"/lib/"$lib_name"; do
            if [ -f "$candidate" ] && { [ -z "$found_lib" ] || [ "$candidate" -nt "$found_lib" ]; }; then
                found_lib="$candidate"
            fi
        done
    fi
    printf '%s' "$found_lib"
}

build_nanocell_toolbox() {
    stage_dir="$1"
    script="$nanocell/scripts/package-toolbox.mjs"
    if [ ! -f "$script" ]; then
        echo "错误：未找到 nanocell 工具箱脚本：$script（请确认相对路径 ../nanocell 或设置 SHINANO_NANOCELL_DIR）" >&2
        exit 1
    fi

    node "$script" --out-dir "$stage_dir"
    wasm_dir=""
    for dir in "$stage_dir"/nanocell-l2-toolbox-*/wasm; do
        if [ -d "$dir" ]; then
            wasm_dir="$dir"
            break
        fi
    done
    if [ -z "$wasm_dir" ]; then
        echo "错误：nanocell package-toolbox.mjs 未在 $stage_dir 中产出 wasm/ 目录" >&2
        exit 1
    fi
    nanocell_toolbox_wasm="$wasm_dir"
}

stage_nanocell_for_rid() {
    rid="$1"
    ffi_stage_dir="$2"
    host_dir="$3"

    is_linux=0
    case "$rid" in
        win-x64)     rust_target="x86_64-pc-windows-msvc";    platform_tag="win32-x64-msvc";   lib_name="nanocell_ffi.dll" ;;
        win-arm64)   rust_target="aarch64-pc-windows-msvc";   platform_tag="win32-arm64-msvc"; lib_name="nanocell_ffi.dll" ;;
        linux-x64)   rust_target="x86_64-unknown-linux-gnu";  platform_tag="linux-x64-gnu";    lib_name="libnanocell_ffi.so"; is_linux=1 ;;
        linux-arm64) rust_target="aarch64-unknown-linux-gnu"; platform_tag="linux-arm64-gnu";  lib_name="libnanocell_ffi.so"; is_linux=1 ;;
        osx-x64)     rust_target="x86_64-apple-darwin";       platform_tag="darwin-x64";       lib_name="libnanocell_ffi.dylib" ;;
        osx-arm64)   rust_target="aarch64-apple-darwin";      platform_tag="darwin-arm64";     lib_name="libnanocell_ffi.dylib" ;;
        *)
            echo "错误：不支持的目标平台 RID（无法映射到 nanocell build-ffi target）：$rid" >&2
            exit 1
            ;;
    esac

    lib_path=""
    if [ -n "$nanocell_prebuilt_ffi" ]; then
        lib_path=$(find_staged_nanocell_lib "$nanocell_prebuilt_ffi" "$platform_tag" "$lib_name")
    elif [ "$rid" != "$host_rid" ]; then
        # 跨平台打包时优先复用 ../nanocell/dist/ffi 中由目标平台或 CI 预先生成的 SDK 产物。
        lib_path=$(find_staged_nanocell_lib "$nanocell/dist/ffi" "$platform_tag" "$lib_name")
    fi

    if [ -n "$lib_path" ]; then
        echo "复用已有 $rid 原生库产物：$lib_path"
    else
        script="$nanocell/scripts/build-ffi.mjs"
        if [ ! -f "$script" ]; then
            echo "错误：未找到 nanocell FFI 构建脚本：$script（请确认相对路径 ../nanocell 或设置 SHINANO_NANOCELL_DIR）" >&2
            exit 1
        fi

        if [ "$is_linux" -eq 1 ] && [ -n "$nanocell_linux_glibc" ]; then
            node "$script" --target "$rust_target" --out-dir "$ffi_stage_dir" --glibc "$nanocell_linux_glibc"
        else
            node "$script" --target "$rust_target" --out-dir "$ffi_stage_dir"
        fi

        lib_path=$(find_staged_nanocell_lib "$ffi_stage_dir" "$platform_tag" "$lib_name")
    fi

    if [ -z "$lib_path" ]; then
        echo "错误：未找到 $rid 所需的 $lib_name（可在对应平台或 CI 构建后放入 ../nanocell/dist/ffi 或设置 SHINANO_NANOCELL_FFI_DIR）" >&2
        exit 1
    fi

    cp "$lib_path" "$host_dir/$lib_name"
    echo "已整理 $rid 原生库：$lib_name"

    mkdir -p "$host_dir/nanocell-wasm"
    cp "$nanocell_toolbox_wasm"/*.wasm "$host_dir/nanocell-wasm/"
    echo "已整理 $rid L2 Wasm 资产到 host/nanocell-wasm/"
}

version=$(dotnet msbuild "$repo/src/Shinano.Host/Shinano.Host.csproj" -getProperty:Version | tr -d '[:space:]')
echo "Shinano $version"
rm -rf "$work"
mkdir -p "$work/bundled-plugins"

# 前端：管理面板构建到宿主 wwwroot，状态页构建到监控 wwwroot，自带插件的专有页面构建到各插件包的 web/。
# 面板构建要读取插件 SDK 的 dist/，pnpm 按依赖顺序先构建 SDK。
pnpm -C "$repo/web" install --frozen-lockfile
pnpm -C "$repo/web" --filter '@shinano/plugin-sdk' --filter '@shinano/panel' --filter '@shinano/status' --filter './plugins/*' run build

# 原生插件：与平台无关，打成与面板上传相同的插件包。原生库与共享程序集由宿主提供，不放进插件包。
for project in "$repo"/plugins/*/*.csproj; do
    # 共享类库没有 plugin.json，随引用它的插件一起构建与打包。
    [ -f "$(dirname "$project")/plugin.json" ] || continue
    name=$(basename "$project" .csproj)
    output="$repo/artifacts/plugins/$name"
    # 先删除上次的输出：构建不会清除源码中已删除的文件，残留的文件会被打进插件包。
    rm -rf "$output"
    dotnet build "$project" -c Release
    id=$(sed -n 's/.*"id"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$output/plugin.json" | head -n 1)
    (cd "$output" && zip -qr "$work/bundled-plugins/$id.zip" . -x 'runtimes/*')
done

nanocell_stage="$work/nanocell"
nanocell_ffi_stage="$nanocell_stage/ffi"
build_nanocell_toolbox "$nanocell_stage/toolbox"

for rid in $runtimes; do
    name="shinano-$version-$rid"
    package="$work/$name"
    # 工具先于宿主发布到同一目录：两者共用运行时文件，重叠的程序集以宿主（含 ASP.NET Core 框架）的版本为准。
    dotnet publish "$repo/src/Shinano.Tool/Shinano.Tool.csproj" -c Release -r "$rid" --self-contained -o "$package/host"
    dotnet publish "$repo/src/Shinano.Host/Shinano.Host.csproj" -c Release -r "$rid" --self-contained -o "$package/host"
    stage_nanocell_for_rid "$rid" "$nanocell_ffi_stage" "$package/host"
    dotnet publish "$repo/src/Shinano.Monitor/Shinano.Monitor.csproj" -c Release -r "$rid" --self-contained -o "$package/monitor"
    cp -R "$work/bundled-plugins" "$package/bundled-plugins"
    cp -R "$repo/scripts" "$package/scripts"
    chmod +x "$package/scripts/"*.sh

    case "$rid" in
        win-*)
            archive="$release/$name.zip"
            rm -f "$archive"
            (cd "$work" && zip -qr "$archive" "$name")
            ;;
        *)
            archive="$release/$name.tar.gz"
            tar -czf "$archive" -C "$work" "$name"
            ;;
    esac
    echo "已生成 $archive"
done

rm -rf "$work"
