#Requires -Version 7.0
# 生成发布包：artifacts/release/shinano-<版本>-<rid>.zip（Windows）或 .tar.gz（Linux/macOS）。
# 默认仅打包当前宿主机平台（如 Windows x64 下为 win-x64）；传入 -Runtime 可指定一个或多个平台。
# 每个包自带运行时，只含目标平台的原生库；目录为 host/（宿主与工具）、monitor/、bundled-plugins/（插件包 zip）、scripts/。
# 需要 .NET SDK、Node.js 与 pnpm。版本号取自 Directory.Build.props。
# 发布打包会调用同级相对路径 ../nanocell（或 -NanocellDir）自带的 scripts/build-ffi.mjs 与
# scripts/package-toolbox.mjs，并按目标平台整理 nanocell_ffi 动态库与 L2 wasm 资产到 host/；
# 跨平台打包时可优先复用 -NanocellFfiDir 或 ../nanocell/dist/ffi 中已构建的 nanocell-ffi SDK 产物，
# 插件包本身继续保持平台无关、不含 runtimes/。
param(
    [string[]] $Runtime = @(),
    [string]   $NanocellDir = '',
    [string]   $NanocellFfiDir = '',
    [string]   $NanocellLinuxGlibc = ''
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$nanocell = if ([string]::IsNullOrWhiteSpace($NanocellDir)) { Join-Path (Split-Path -Parent $repo) 'nanocell' } else { $NanocellDir }
$release = Join-Path $repo 'artifacts/release'
$work = Join-Path $release 'work'

function Get-HostRid {
    $os = if ($IsWindows) { 'win' } elseif ($IsMacOS) { 'osx' } else { 'linux' }
    $arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
    return "$os-$arch"
}

$hostRid = Get-HostRid
if ($Runtime.Count -eq 0) {
    $Runtime = @($hostRid)
}

function Get-NanocellTargetSpec([string] $rid) {
    switch ($rid) {
        'win-x64'     { return @{ Target = 'x86_64-pc-windows-msvc';     PlatformTag = 'win32-x64-msvc';   LibName = 'nanocell_ffi.dll';      IsLinux = $false } }
        'win-arm64'   { return @{ Target = 'aarch64-pc-windows-msvc';    PlatformTag = 'win32-arm64-msvc'; LibName = 'nanocell_ffi.dll';      IsLinux = $false } }
        'linux-x64'   { return @{ Target = 'x86_64-unknown-linux-gnu';   PlatformTag = 'linux-x64-gnu';    LibName = 'libnanocell_ffi.so';    IsLinux = $true } }
        'linux-arm64' { return @{ Target = 'aarch64-unknown-linux-gnu';  PlatformTag = 'linux-arm64-gnu';  LibName = 'libnanocell_ffi.so';    IsLinux = $true } }
        'osx-x64'     { return @{ Target = 'x86_64-apple-darwin';        PlatformTag = 'darwin-x64';       LibName = 'libnanocell_ffi.dylib'; IsLinux = $false } }
        'osx-arm64'   { return @{ Target = 'aarch64-apple-darwin';       PlatformTag = 'darwin-arm64';     LibName = 'libnanocell_ffi.dylib'; IsLinux = $false } }
        default       { throw "不支持的目标平台 RID（无法映射到 nanocell build-ffi target）：$rid" }
    }
}

function Find-StagedNanocellLib([string] $searchRoot, [string] $platformTag, [string] $libName) {
    if ([string]::IsNullOrWhiteSpace($searchRoot) -or -not (Test-Path $searchRoot)) {
        return $null
    }

    return Get-ChildItem $searchRoot -Directory -Filter "nanocell-ffi-*-$platformTag" |
        Sort-Object LastWriteTimeUtc -Descending |
        ForEach-Object { Join-Path $_.FullName "lib/$libName" } |
        Where-Object { Test-Path $_ } |
        Select-Object -First 1
}

function Build-NanocellToolbox([string] $nanocellRoot, [string] $stageDir) {
    $script = Join-Path $nanocellRoot 'scripts/package-toolbox.mjs'
    if (-not (Test-Path $script)) {
        throw "未找到 nanocell 工具箱脚本：$script（请确认相对路径 ../nanocell 或通过 -NanocellDir 指定）"
    }

    # 重定向到宿主控制台，避免外部进程 stdout 混入 PowerShell 函数返回值。
    Invoke-Native node $script --out-dir $stageDir | Out-Host
    $wasmDir = Get-ChildItem $stageDir -Directory -Filter 'nanocell-l2-toolbox-*' |
        ForEach-Object { Join-Path $_.FullName 'wasm' } |
        Where-Object { Test-Path $_ } |
        Select-Object -First 1
    if (-not $wasmDir) {
        throw "nanocell package-toolbox.mjs 未在 $stageDir 中产出 wasm/ 目录"
    }

    return [string]$wasmDir
}

function Stage-NanocellForRid([string] $nanocellRoot, [string] $rid, [string] $currentHostRid, [string] $ffiStageDir, [string] $prebuiltFfiDir, [string] $toolboxWasmDir, [string] $hostDir, [string] $linuxGlibc) {
    $spec = Get-NanocellTargetSpec $rid
    $libPath = $null

    if (-not [string]::IsNullOrWhiteSpace($prebuiltFfiDir)) {
        $libPath = Find-StagedNanocellLib $prebuiltFfiDir $spec.PlatformTag $spec.LibName
    }
    elseif ($rid -ne $currentHostRid) {
        # 跨平台打包时优先复用 ../nanocell/dist/ffi 中由目标平台或 CI 预先生成的 SDK 产物。
        $libPath = Find-StagedNanocellLib (Join-Path $nanocellRoot 'dist/ffi') $spec.PlatformTag $spec.LibName
    }

    if ($libPath) {
        Write-Host "复用已有 $rid 原生库产物：$libPath"
    }
    else {
        $script = Join-Path $nanocellRoot 'scripts/build-ffi.mjs'
        if (-not (Test-Path $script)) {
            throw "未找到 nanocell FFI 构建脚本：$script（请确认相对路径 ../nanocell 或通过 -NanocellDir 指定）"
        }

        $buildArgs = @($script, '--target', $spec.Target, '--out-dir', $ffiStageDir)
        if ($spec.IsLinux -and -not [string]::IsNullOrWhiteSpace($linuxGlibc)) {
            $buildArgs += @('--glibc', $linuxGlibc)
        }

        Invoke-Native node @buildArgs | Out-Host
        $libPath = Find-StagedNanocellLib $ffiStageDir $spec.PlatformTag $spec.LibName
    }

    if (-not $libPath) {
        throw "未找到 $rid 所需的 $($spec.LibName)（可在对应平台或 CI 构建后放入 ../nanocell/dist/ffi 或通过 -NanocellFfiDir 指定）"
    }

    Copy-Item $libPath (Join-Path $hostDir $spec.LibName) -Force
    Write-Host "已整理 $rid 原生库：$($spec.LibName)（$([math]::Round((Get-Item $libPath).Length / 1MB, 1)) MiB）"

    $wasmFiles = @(Get-ChildItem -LiteralPath $toolboxWasmDir -Filter '*.wasm' -File)
    if ($wasmFiles.Count -eq 0) {
        throw "未在 $toolboxWasmDir 中找到任何 L2 .wasm 资产"
    }

    $wasmDest = Join-Path $hostDir 'nanocell-wasm'
    New-Item -ItemType Directory -Force $wasmDest | Out-Null
    foreach ($file in $wasmFiles) {
        Copy-Item $file.FullName (Join-Path $wasmDest $file.Name) -Force
    }
    Write-Host "已整理 $rid L2 Wasm 资产到 host/nanocell-wasm/（共 $($wasmFiles.Count) 个组件）"
}

# pnpm 等命令可能是 PowerShell 脚本形式的垫片，参数必须以变量展开传递，不能传数组表达式。
function Invoke-Native {
    $command, $rest = $args
    & $command @rest
    if ($LASTEXITCODE -ne 0) { throw "命令失败（退出码 $LASTEXITCODE）：$($args -join ' ')" }
}

# 用 .NET 写 tar.gz：在 Windows 上同样能为 Linux 可执行文件（宿主、工具、监控、createdump 与 .sh 脚本）设置执行权限。
function Write-LinuxArchive([string] $source, [string] $baseName, [string] $archive) {
    $executable = [System.IO.UnixFileMode]'UserRead, UserWrite, UserExecute, GroupRead, GroupExecute, OtherRead, OtherExecute'
    $regular = [System.IO.UnixFileMode]'UserRead, UserWrite, GroupRead, OtherRead'
    $file = [System.IO.File]::Create($archive)
    $gzip = [System.IO.Compression.GZipStream]::new($file, [System.IO.Compression.CompressionLevel]::Optimal)
    $writer = [System.Formats.Tar.TarWriter]::new($gzip, [System.Formats.Tar.TarEntryFormat]::Pax, $false)
    try {
        foreach ($item in Get-ChildItem $source -Recurse -File) {
            $relative = [System.IO.Path]::GetRelativePath($source, $item.FullName).Replace([char]92, [char]'/')
            $entry = [System.Formats.Tar.PaxTarEntry]::new([System.Formats.Tar.TarEntryType]::RegularFile, "$baseName/$relative")
            $isProgram = ($relative -match '^(host|monitor)/(Shinano\.(Host|Tool|Monitor)|createdump)$') -or $relative.EndsWith('.sh')
            $entry.Mode = $isProgram ? $executable : $regular
            $entry.DataStream = [System.IO.File]::OpenRead($item.FullName)
            try { $writer.WriteEntry($entry) } finally { $entry.DataStream.Dispose() }
        }
    }
    finally {
        $writer.Dispose()
        $gzip.Dispose()
        $file.Dispose()
    }
}

$version = (Invoke-Native dotnet msbuild (Join-Path $repo 'src/Shinano.Host/Shinano.Host.csproj') '-getProperty:Version' | Out-String).Trim()
Write-Host "Shinano $version"
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory -Force $work | Out-Null

# 前端：管理面板构建到宿主 wwwroot，状态页构建到监控 wwwroot，自带插件的专有页面构建到各插件包的 web/。
# 面板构建要读取插件 SDK 的 dist/，pnpm 按依赖顺序先构建 SDK。
Invoke-Native pnpm -C (Join-Path $repo 'web') install --frozen-lockfile
Invoke-Native pnpm -C (Join-Path $repo 'web') --filter '@shinano/plugin-sdk' --filter '@shinano/panel' --filter '@shinano/status' --filter './plugins/*' run build

# 原生插件：与平台无关，打成与面板上传相同的插件包。原生库与共享程序集由宿主提供，不放进插件包。
$plugins = Join-Path $work 'bundled-plugins'
New-Item -ItemType Directory -Force $plugins | Out-Null
foreach ($project in Get-ChildItem (Join-Path $repo 'plugins') -Filter '*.csproj' -Recurse) {
    # 共享类库没有 plugin.json，随引用它的插件一起构建与打包。
    if (-not (Test-Path (Join-Path $project.DirectoryName 'plugin.json'))) { continue }
    # 先删除上次的输出：构建不会清除源码中已删除的文件，残留的文件会被打进插件包。
    $output = Join-Path $repo "artifacts/plugins/$($project.BaseName)"
    if (Test-Path $output) { Remove-Item $output -Recurse -Force }
    Invoke-Native dotnet build $project.FullName -c Release
    $manifest = Get-Content (Join-Path $output 'plugin.json') -Raw | ConvertFrom-Json
    $content = Join-Path $work "plugin-$($manifest.id)"
    Copy-Item $output $content -Recurse
    Remove-Item (Join-Path $content 'runtimes') -Recurse -Force -ErrorAction SilentlyContinue
    [System.IO.Compression.ZipFile]::CreateFromDirectory($content, (Join-Path $plugins "$($manifest.id).zip"))
    Remove-Item $content -Recurse -Force
}

$nanocellStage = Join-Path $work 'nanocell'
$nanocellFfiStage = Join-Path $nanocellStage 'ffi'
$nanocellToolboxWasm = Build-NanocellToolbox $nanocell (Join-Path $nanocellStage 'toolbox')

foreach ($rid in $Runtime) {
    $name = "shinano-$version-$rid"
    $package = Join-Path $work $name
    # 工具先于宿主发布到同一目录：两者共用运行时文件，重叠的程序集以宿主（含 ASP.NET Core 框架）的版本为准。
    Invoke-Native dotnet publish (Join-Path $repo 'src/Shinano.Tool/Shinano.Tool.csproj') -c Release -r $rid --self-contained -o (Join-Path $package 'host')
    Invoke-Native dotnet publish (Join-Path $repo 'src/Shinano.Host/Shinano.Host.csproj') -c Release -r $rid --self-contained -o (Join-Path $package 'host')
    Stage-NanocellForRid $nanocell $rid $hostRid $nanocellFfiStage $NanocellFfiDir $nanocellToolboxWasm (Join-Path $package 'host') $NanocellLinuxGlibc
    Invoke-Native dotnet publish (Join-Path $repo 'src/Shinano.Monitor/Shinano.Monitor.csproj') -c Release -r $rid --self-contained -o (Join-Path $package 'monitor')
    Copy-Item $plugins (Join-Path $package 'bundled-plugins') -Recurse
    Copy-Item (Join-Path $repo 'scripts') (Join-Path $package 'scripts') -Recurse

    if ($rid.StartsWith('win')) {
        $archive = Join-Path $release "$name.zip"
        if (Test-Path $archive) { Remove-Item $archive -Force }
        [System.IO.Compression.ZipFile]::CreateFromDirectory($package, $archive, [System.IO.Compression.CompressionLevel]::Optimal, $true)
    }
    else {
        $archive = Join-Path $release "$name.tar.gz"
        Write-LinuxArchive $package $name $archive
    }

    Write-Host "已生成 $archive（$([math]::Round((Get-Item $archive).Length / 1MB, 1)) MiB）"
}

Remove-Item $work -Recurse -Force
