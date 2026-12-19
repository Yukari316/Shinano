using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Shinano.Plugin.Gemini.Sandbox;

/// <summary>
/// <c>nanocell-ffi</c> C-ABI 原生动态库绑定封装：通过 <see cref="NativeLibrary" /> 动态加载
/// <c>nanocell_ffi.dll</c> / <c>libnanocell_ffi.so</c> / <c>libnanocell_ffi.dylib</c>，
/// 使用非托管函数指针与 <c>[UnmanagedCallersOnly]</c> 静态回调桥接零分配直连 Rust 运行时。
/// </summary>
public sealed unsafe class NanocellNative : IDisposable
{
    /// <summary>期望的 <c>nanocell-ffi</c> ABI 版本号。</summary>
    public const uint EXPECTED_ABI_VERSION = 1;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, NanocellNative> LoadedLibraries =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private nint _libraryHandle;

    private readonly delegate* unmanaged[Cdecl]<uint> _abiVersion;
    private readonly delegate* unmanaged[Cdecl]<NanocellBuffer> _capabilitiesJson;
    private readonly delegate* unmanaged[Cdecl]<NanocellBuffer, void> _bufferFree;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nuint, void> _replySetJson;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nuint, void> _replySetText;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nuint, byte*, nuint, void> _replySetBinary;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nuint, void> _replySetError;
    private readonly delegate* unmanaged[Cdecl]<byte*, nuint, NanocellBuffer*, nint> _runtimeCreate;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _runtimeDestroy;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> _abortCreate;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _abortTrigger;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _abortDestroy;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nuint, NanocellBuffer*, nint> _sessionCreate;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _sessionDestroy;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nuint, NanocellBuffer*, int> _sessionSetNetworkPolicy;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nuint, NanocellBuffer*, int> _sessionRegisterPtcTools;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, int> _sessionSetPtcHandler;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nuint, NanocellBuffer*, int> _sessionRegisterStagedTools;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, int> _sessionSetStagedHandler;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nuint, NanocellBuffer*, NanocellBuffer> _sessionGenerateStubs;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, byte*, nuint, byte*, nuint, nint, NanocellBuffer*, NanocellBuffer> _sessionExec;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nuint, byte*, nuint, byte, NanocellBuffer*, int> _sessionVfsWrite;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nuint, NanocellBuffer*, NanocellBuffer> _sessionVfsRead;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nuint, NanocellBuffer*, NanocellBuffer> _sessionVfsStat;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nuint, NanocellBuffer*, NanocellBuffer> _sessionVfsListDir;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nuint, byte, NanocellBuffer*, int> _sessionVfsMkdir;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nuint, byte, byte, NanocellBuffer*, int> _sessionVfsRm;

    private NanocellNative(nint libraryHandle, string resolvedPath)
    {
        _libraryHandle = libraryHandle;
        ResolvedPath   = resolvedPath;

        _abiVersion                 = (delegate* unmanaged[Cdecl]<uint>)GetExport(libraryHandle, "nanocell_ffi_abi_version");
        _capabilitiesJson           = (delegate* unmanaged[Cdecl]<NanocellBuffer>)GetExport(libraryHandle, "nanocell_ffi_capabilities_json");
        _bufferFree                 = (delegate* unmanaged[Cdecl]<NanocellBuffer, void>)GetExport(libraryHandle, "nanocell_buffer_free");
        _replySetJson               = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, void>)GetExport(libraryHandle, "nanocell_reply_set_json");
        _replySetText               = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, void>)GetExport(libraryHandle, "nanocell_reply_set_text");
        _replySetBinary             = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, byte*, nuint, void>)GetExport(libraryHandle, "nanocell_reply_set_binary");
        _replySetError              = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, void>)GetExport(libraryHandle, "nanocell_reply_set_error");
        _runtimeCreate              = (delegate* unmanaged[Cdecl]<byte*, nuint, NanocellBuffer*, nint>)GetExport(libraryHandle, "nanocell_runtime_create");
        _runtimeDestroy             = (delegate* unmanaged[Cdecl]<nint, void>)GetExport(libraryHandle, "nanocell_runtime_destroy");
        _abortCreate                = (delegate* unmanaged[Cdecl]<nint, nint>)GetExport(libraryHandle, "nanocell_abort_create");
        _abortTrigger               = (delegate* unmanaged[Cdecl]<nint, void>)GetExport(libraryHandle, "nanocell_abort_trigger");
        _abortDestroy               = (delegate* unmanaged[Cdecl]<nint, void>)GetExport(libraryHandle, "nanocell_abort_destroy");
        _sessionCreate              = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, NanocellBuffer*, nint>)GetExport(libraryHandle, "nanocell_session_create");
        _sessionDestroy             = (delegate* unmanaged[Cdecl]<nint, void>)GetExport(libraryHandle, "nanocell_session_destroy");
        _sessionSetNetworkPolicy    = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, NanocellBuffer*, int>)GetExport(libraryHandle, "nanocell_session_set_network_policy");
        _sessionRegisterPtcTools    = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, NanocellBuffer*, int>)GetExport(libraryHandle, "nanocell_session_register_ptc_tools");
        _sessionSetPtcHandler       = (delegate* unmanaged[Cdecl]<nint, nint, nint, int>)GetExport(libraryHandle, "nanocell_session_set_ptc_handler");
        _sessionRegisterStagedTools = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, NanocellBuffer*, int>)GetExport(libraryHandle, "nanocell_session_register_staged_tools");
        _sessionSetStagedHandler    = (delegate* unmanaged[Cdecl]<nint, nint, nint, int>)GetExport(libraryHandle, "nanocell_session_set_staged_handler");
        _sessionGenerateStubs       = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, NanocellBuffer*, NanocellBuffer>)GetExport(libraryHandle, "nanocell_session_generate_stubs");
        _sessionExec                = (delegate* unmanaged[Cdecl]<nint, nint, byte*, nuint, byte*, nuint, nint, NanocellBuffer*, NanocellBuffer>)GetExport(libraryHandle, "nanocell_session_exec");
        _sessionVfsWrite            = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, byte*, nuint, byte, NanocellBuffer*, int>)GetExport(libraryHandle, "nanocell_session_vfs_write");
        _sessionVfsRead             = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, NanocellBuffer*, NanocellBuffer>)GetExport(libraryHandle, "nanocell_session_vfs_read");
        _sessionVfsStat             = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, NanocellBuffer*, NanocellBuffer>)GetExport(libraryHandle, "nanocell_session_vfs_stat");
        _sessionVfsListDir          = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, NanocellBuffer*, NanocellBuffer>)GetExport(libraryHandle, "nanocell_session_vfs_list_dir");
        _sessionVfsMkdir            = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, byte, NanocellBuffer*, int>)GetExport(libraryHandle, "nanocell_session_vfs_mkdir");
        _sessionVfsRm               = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, byte, byte, NanocellBuffer*, int>)GetExport(libraryHandle, "nanocell_session_vfs_rm");

        uint abi = _abiVersion();
        if (abi != EXPECTED_ABI_VERSION)
        {
            NativeLibrary.Free(libraryHandle);
            _libraryHandle = 0;
            throw new InvalidOperationException($"nanocell_ffi ABI 版本不匹配：期望 {EXPECTED_ABI_VERSION}，实际 {abi}");
        }
    }

    /// <summary>实际加载的原生动态库路径。</summary>
    public string ResolvedPath { get; }

    /// <summary>返回当前平台对应的 <c>nanocell_ffi</c> 动态库文件名。</summary>
    public static string PlatformLibraryFileName =>
        OperatingSystem.IsWindows()
            ? "nanocell_ffi.dll"
            : OperatingSystem.IsMacOS()
                ? "libnanocell_ffi.dylib"
                : "libnanocell_ffi.so";

    /// <summary>返回当前平台运行时标识符（如 <c>win-x64</c>、<c>linux-x64</c>、<c>linux-arm64</c>）。</summary>
    public static string CurrentRid
    {
        get
        {
            string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
            string arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64   => "x64",
                Architecture.Arm64 => "arm64",
                Architecture.X86   => "x86",
                _                  => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
            };
            return $"{os}-{arch}";
        }
    }

    /// <summary>按给定候选路径加载（并按路径进程级复用）<c>nanocell_ffi</c> 原生库。</summary>
    public static NanocellNative Load(string libraryPath)
    {
        if (string.IsNullOrWhiteSpace(libraryPath))
            throw new ArgumentException("动态库路径不能为空", nameof(libraryPath));

        string fullPath = Path.GetFullPath(libraryPath);
        return LoadedLibraries.GetOrAdd(
            fullPath,
            static path =>
            {
                nint handle = NativeLibrary.Load(path);
                return new NanocellNative(handle, path);
            });
    }

    /// <summary>按优先级自动探测 <c>nanocell_ffi</c> 动态库路径；找不到时返回 null。</summary>
    public static string? DiscoverLibraryPath(string? configuredPath, string? dataDirectory = null)
    {
        string fileName = PlatformLibraryFileName;
        string rid = CurrentRid;

        foreach (string candidate in EnumerateLibraryCandidates(configuredPath, dataDirectory, fileName, rid))
        {
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        return null;
    }

    /// <summary>按优先级自动探测 L2 Bash <c>wasm/</c> 资产目录（须包含 <c>brush.wasm</c>）；找不到时返回 null。</summary>
    public static string? DiscoverWasmDir(string? configuredPath, string? dataDirectory = null)
    {
        foreach (string candidate in EnumerateWasmDirCandidates(configuredPath, dataDirectory))
        {
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "brush.wasm")))
                return Path.GetFullPath(candidate);
        }

        return null;
    }

    /// <summary>获取原生库能力 JSON 描述。</summary>
    public string GetCapabilitiesJson()
    {
        ThrowIfDisposed();
        NanocellBuffer buf = _capabilitiesJson();
        return ConsumeBufferUtf8(buf);
    }

    /// <summary>创建进程级 Rust 运行时句柄。</summary>
    public nint CreateRuntime(NanocellRuntimeConfig config)
    {
        ThrowIfDisposed();
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(config, JsonOptions);
        NanocellBuffer err = default;
        fixed (byte* pJson = jsonBytes)
        {
            nint handle = _runtimeCreate(pJson, (nuint)jsonBytes.Length, &err);
            string? error = ConsumeBufferUtf8OrNull(err);
            if (handle == 0)
                throw new InvalidOperationException(error ?? "创建 nanocell 运行时失败");
            return handle;
        }
    }

    /// <summary>销毁 Rust 运行时句柄。</summary>
    public void DestroyRuntime(nint runtime)
    {
        if (_libraryHandle == 0 || runtime == 0) return;
        _runtimeDestroy(runtime);
    }

    /// <summary>创建与运行时绑定的取消句柄。</summary>
    public nint CreateAbortHandle(nint runtime)
    {
        ThrowIfDisposed();
        return _abortCreate(runtime);
    }

    /// <summary>触发取消信号，立即中断正在执行的 L1 或 L2 沙箱任务。</summary>
    public void TriggerAbort(nint abortHandle)
    {
        if (_libraryHandle == 0 || abortHandle == 0) return;
        _abortTrigger(abortHandle);
    }

    /// <summary>销毁取消句柄。</summary>
    public void DestroyAbortHandle(nint abortHandle)
    {
        if (_libraryHandle == 0 || abortHandle == 0) return;
        _abortDestroy(abortHandle);
    }

    /// <summary>创建独立沙箱会话。</summary>
    public nint CreateSession(nint runtime, NanocellSessionConfig config)
    {
        ThrowIfDisposed();
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(config, JsonOptions);
        NanocellBuffer err = default;
        fixed (byte* pJson = jsonBytes)
        {
            nint handle = _sessionCreate(runtime, pJson, (nuint)jsonBytes.Length, &err);
            string? error = ConsumeBufferUtf8OrNull(err);
            if (handle == 0)
                throw new InvalidOperationException(error ?? "创建 nanocell 会话失败");
            return handle;
        }
    }

    /// <summary>销毁沙箱会话。</summary>
    public void DestroySession(nint session)
    {
        if (_libraryHandle == 0 || session == 0) return;
        _sessionDestroy(session);
    }

    /// <summary>热更新会话网络访问策略。</summary>
    public void SetNetworkPolicy(nint session, NanocellNetworkPolicy policy)
    {
        ThrowIfDisposed();
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(policy, JsonOptions);
        NanocellBuffer err = default;
        fixed (byte* pJson = jsonBytes)
        {
            int status = _sessionSetNetworkPolicy(session, pJson, (nuint)jsonBytes.Length, &err);
            string? error = ConsumeBufferUtf8OrNull(err);
            if (status != 0)
                throw new InvalidOperationException(error ?? "更新沙箱网络策略失败");
        }
    }

    /// <summary>向会话注册 PTC 工具规格。</summary>
    public void RegisterPtcTools(nint session, IReadOnlyList<NanocellPtcToolSpec> specs)
    {
        ThrowIfDisposed();
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(specs, JsonOptions);
        NanocellBuffer err = default;
        fixed (byte* pJson = jsonBytes)
        {
            int status = _sessionRegisterPtcTools(session, pJson, (nuint)jsonBytes.Length, &err);
            string? error = ConsumeBufferUtf8OrNull(err);
            if (status != 0)
                throw new InvalidOperationException(error ?? "注册 PTC 工具失败");
        }
    }

    /// <summary>向会话注册受控外部工具规格。</summary>
    public void RegisterStagedTools(nint session, IReadOnlyList<NanocellStagedToolSpec> specs)
    {
        ThrowIfDisposed();
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(specs, JsonOptions);
        NanocellBuffer err = default;
        fixed (byte* pJson = jsonBytes)
        {
            int status = _sessionRegisterStagedTools(session, pJson, (nuint)jsonBytes.Length, &err);
            string? error = ConsumeBufferUtf8OrNull(err);
            if (status != 0)
                throw new InvalidOperationException(error ?? "注册受控外部工具失败");
        }
    }

    /// <summary>安装会话的 PTC 与受控外部工具 C 回调桥接。</summary>
    internal void BindCallbacks(nint session, nint callbackContextHandle)
    {
        ThrowIfDisposed();
        nint ptcFn = (nint)(delegate* unmanaged[Cdecl]<nint, byte*, nuint, byte*, nuint, nint, void>)&OnPtcCallback;
        nint stagedFn = (nint)(delegate* unmanaged[Cdecl]<nint, byte*, nuint, nint, void>)&OnStagedCallback;
        if (_sessionSetPtcHandler(session, ptcFn, callbackContextHandle) != 0)
            throw new InvalidOperationException("绑定沙箱 PTC 回调失败");
        if (_sessionSetStagedHandler(session, stagedFn, callbackContextHandle) != 0)
            throw new InvalidOperationException("绑定沙箱受控外部工具回调失败");
    }

    /// <summary>清除会话回调指针（销毁前调用，防止在途回调访问已释放上下文）。</summary>
    internal void ClearCallbacks(nint session)
    {
        if (_libraryHandle == 0 || session == 0) return;
        _sessionSetPtcHandler(session, 0, 0);
        _sessionSetStagedHandler(session, 0, 0);
    }

    /// <summary>生成指定语言（<c>ts</c> 或 <c>py</c>）的 PTC + 受控外部工具声明存根。</summary>
    public string GenerateStubs(nint session, string lang)
    {
        ThrowIfDisposed();
        byte[] langBytes = Encoding.UTF8.GetBytes(lang);
        NanocellBuffer err = default;
        fixed (byte* pLang = langBytes)
        {
            NanocellBuffer outBuf = _sessionGenerateStubs(session, pLang, (nuint)langBytes.Length, &err);
            string? error = ConsumeBufferUtf8OrNull(err);
            if (error is not null)
            {
                _bufferFree(outBuf);
                throw new InvalidOperationException(error);
            }

            return ConsumeBufferUtf8(outBuf);
        }
    }

    /// <summary>在会话中同步执行一段代码或 Bash 命令（须在后台线程池线程中调用以免阻塞异步调度）。</summary>
    public NanocellExecResult Exec(nint runtime, nint session, NanocellExecRequest request, byte[]? stdin, nint abortHandle)
    {
        ThrowIfDisposed();
        byte[] reqBytes = JsonSerializer.SerializeToUtf8Bytes(request, JsonOptions);
        byte[] stdinBytes = stdin ?? [];
        NanocellBuffer err = default;
        fixed (byte* pReq = reqBytes)
        fixed (byte* pStdin = stdinBytes)
        {
            NanocellBuffer outBuf = _sessionExec(
                runtime,
                session,
                pReq,
                (nuint)reqBytes.Length,
                stdinBytes.Length > 0 ? pStdin : null,
                (nuint)stdinBytes.Length,
                abortHandle,
                &err);
            string? error = ConsumeBufferUtf8OrNull(err);
            if (error is not null)
            {
                _bufferFree(outBuf);
                throw new InvalidOperationException(error);
            }

            string json = ConsumeBufferUtf8(outBuf);
            return JsonSerializer.Deserialize<NanocellExecResult>(json, JsonOptions)
                   ?? throw new InvalidOperationException("反序列化沙箱执行结果失败");
        }
    }

    /// <summary>向会话 VFS 写入文件。</summary>
    public void VfsWrite(nint session, string path, ReadOnlySpan<byte> data, bool recursive = true)
    {
        ThrowIfDisposed();
        byte[] pathBytes = Encoding.UTF8.GetBytes(path);
        NanocellBuffer err = default;
        fixed (byte* pPath = pathBytes)
        fixed (byte* pData = data)
        {
            int status = _sessionVfsWrite(
                session,
                pPath,
                (nuint)pathBytes.Length,
                data.Length > 0 ? pData : null,
                (nuint)data.Length,
                recursive ? (byte)1 : (byte)0,
                &err);
            string? error = ConsumeBufferUtf8OrNull(err);
            if (status != 0)
                throw new InvalidOperationException(error ?? $"写入沙箱 VFS 文件失败：{path}");
        }
    }

    /// <summary>从会话 VFS 读取原始字节。</summary>
    public byte[] VfsRead(nint session, string path)
    {
        ThrowIfDisposed();
        byte[] pathBytes = Encoding.UTF8.GetBytes(path);
        NanocellBuffer err = default;
        fixed (byte* pPath = pathBytes)
        {
            NanocellBuffer outBuf = _sessionVfsRead(session, pPath, (nuint)pathBytes.Length, &err);
            string? error = ConsumeBufferUtf8OrNull(err);
            if (error is not null)
            {
                _bufferFree(outBuf);
                throw new InvalidOperationException(error);
            }

            return ConsumeBufferBytes(outBuf);
        }
    }

    /// <summary>读取会话 VFS 路径元数据。</summary>
    public NanocellVfsStat VfsStat(nint session, string path)
    {
        ThrowIfDisposed();
        byte[] pathBytes = Encoding.UTF8.GetBytes(path);
        NanocellBuffer err = default;
        fixed (byte* pPath = pathBytes)
        {
            NanocellBuffer outBuf = _sessionVfsStat(session, pPath, (nuint)pathBytes.Length, &err);
            string? error = ConsumeBufferUtf8OrNull(err);
            if (error is not null)
            {
                _bufferFree(outBuf);
                throw new InvalidOperationException(error);
            }

            string json = ConsumeBufferUtf8(outBuf);
            return JsonSerializer.Deserialize<NanocellVfsStat>(json, JsonOptions)
                   ?? throw new InvalidOperationException($"解析 VFS 元数据失败：{path}");
        }
    }

    /// <summary>列出会话 VFS 目录内容。</summary>
    public NanocellVfsDirEntry[] VfsListDir(nint session, string path)
    {
        ThrowIfDisposed();
        byte[] pathBytes = Encoding.UTF8.GetBytes(path);
        NanocellBuffer err = default;
        fixed (byte* pPath = pathBytes)
        {
            NanocellBuffer outBuf = _sessionVfsListDir(session, pPath, (nuint)pathBytes.Length, &err);
            string? error = ConsumeBufferUtf8OrNull(err);
            if (error is not null)
            {
                _bufferFree(outBuf);
                throw new InvalidOperationException(error);
            }

            string json = ConsumeBufferUtf8(outBuf);
            return JsonSerializer.Deserialize<NanocellVfsDirEntry[]>(json, JsonOptions) ?? [];
        }
    }

    /// <summary>在会话 VFS 中创建目录。</summary>
    public void VfsMkdir(nint session, string path, bool recursive = true)
    {
        ThrowIfDisposed();
        byte[] pathBytes = Encoding.UTF8.GetBytes(path);
        NanocellBuffer err = default;
        fixed (byte* pPath = pathBytes)
        {
            int status = _sessionVfsMkdir(session, pPath, (nuint)pathBytes.Length, recursive ? (byte)1 : (byte)0, &err);
            string? error = ConsumeBufferUtf8OrNull(err);
            if (status != 0)
                throw new InvalidOperationException(error ?? $"创建沙箱目录失败：{path}");
        }
    }

    /// <summary>删除会话 VFS 路径。</summary>
    public void VfsRemove(nint session, string path, bool recursive = false, bool force = false)
    {
        ThrowIfDisposed();
        byte[] pathBytes = Encoding.UTF8.GetBytes(path);
        NanocellBuffer err = default;
        fixed (byte* pPath = pathBytes)
        {
            int status = _sessionVfsRm(
                session,
                pPath,
                (nuint)pathBytes.Length,
                recursive ? (byte)1 : (byte)0,
                force ? (byte)1 : (byte)0,
                &err);
            string? error = ConsumeBufferUtf8OrNull(err);
            if (status != 0)
                throw new InvalidOperationException(error ?? $"删除沙箱路径失败：{path}");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Rust cdylib 进程级缓存并随进程退出自动卸载，不主动 FreeLibrary 以避免跨线程 TLS 竞态。
    }

    internal void WriteReplyToSink(nint replySink, NanocellHostToolReply reply)
    {
        if (replySink == 0 || _libraryHandle == 0) return;

        if (!string.IsNullOrEmpty(reply.Error))
        {
            byte[] errBytes = Encoding.UTF8.GetBytes(reply.Error);
            fixed (byte* pErr = errBytes)
                _replySetError(replySink, pErr, (nuint)errBytes.Length);
            return;
        }

        if (reply.BinaryData is not null)
        {
            byte[] mimeBytes = Encoding.UTF8.GetBytes(string.IsNullOrWhiteSpace(reply.BinaryMediaType)
                ? "application/octet-stream"
                : reply.BinaryMediaType);
            fixed (byte* pMime = mimeBytes)
            fixed (byte* pData = reply.BinaryData)
            {
                _replySetBinary(
                    replySink,
                    pMime,
                    (nuint)mimeBytes.Length,
                    reply.BinaryData.Length > 0 ? pData : null,
                    (nuint)reply.BinaryData.Length);
            }

            return;
        }

        if (reply.Json is not null)
        {
            byte[] jsonBytes = Encoding.UTF8.GetBytes(reply.Json);
            fixed (byte* pJson = jsonBytes)
                _replySetJson(replySink, pJson, (nuint)jsonBytes.Length);
            return;
        }

        byte[] textBytes = Encoding.UTF8.GetBytes(reply.Text ?? string.Empty);
        fixed (byte* pText = textBytes)
            _replySetText(replySink, pText, (nuint)textBytes.Length);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnPtcCallback(
        nint  userData,
        byte* metaJsonPtr,
        nuint metaJsonLen,
        byte* binaryPtr,
        nuint binaryLen,
        nint  replySink)
    {
        if (userData == 0) return;

        NanocellCallbackDispatcher? dispatcher = null;
        try
        {
            GCHandle handle = GCHandle.FromIntPtr(userData);
            dispatcher = handle.Target as NanocellCallbackDispatcher;
            if (dispatcher is null) return;

            string metaJson = metaJsonPtr is not null && metaJsonLen > 0
                ? Encoding.UTF8.GetString(metaJsonPtr, checked((int)metaJsonLen))
                : "{}";
            byte[]? binary = null;
            if (binaryPtr is not null && binaryLen > 0)
            {
                int len = checked((int)binaryLen);
                binary = new byte[len];
                new ReadOnlySpan<byte>(binaryPtr, len).CopyTo(binary);
            }

            NanocellHostToolReply reply = dispatcher.HandlePtc(metaJson, binary);
            dispatcher.Native.WriteReplyToSink(replySink, reply);
        }
        catch (Exception exception)
        {
            dispatcher?.Native.WriteReplyToSink(replySink, NanocellHostToolReply.FromError($"宿主 PTC 回调异常：{exception.Message}"));
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnStagedCallback(
        nint  userData,
        byte* invocationJsonPtr,
        nuint invocationJsonLen,
        nint  replySink)
    {
        if (userData == 0) return;

        NanocellCallbackDispatcher? dispatcher = null;
        try
        {
            GCHandle handle = GCHandle.FromIntPtr(userData);
            dispatcher = handle.Target as NanocellCallbackDispatcher;
            if (dispatcher is null) return;

            string invJson = invocationJsonPtr is not null && invocationJsonLen > 0
                ? Encoding.UTF8.GetString(invocationJsonPtr, checked((int)invocationJsonLen))
                : "{}";
            NanocellHostToolReply reply = dispatcher.HandleStaged(invJson);
            dispatcher.Native.WriteReplyToSink(replySink, reply);
        }
        catch (Exception exception)
        {
            dispatcher?.Native.WriteReplyToSink(replySink, NanocellHostToolReply.FromError($"宿主受控外部工具异常：{exception.Message}"));
        }
    }

    private byte[] ConsumeBufferBytes(NanocellBuffer buf)
    {
        try
        {
            if (buf.Ptr is null || buf.Len == 0)
                return [];

            int len = checked((int)buf.Len);
            byte[] copy = new byte[len];
            new ReadOnlySpan<byte>(buf.Ptr, len).CopyTo(copy);
            return copy;
        }
        finally
        {
            if (buf.Ptr is not null)
                _bufferFree(buf);
        }
    }

    private string ConsumeBufferUtf8(NanocellBuffer buf)
    {
        byte[] bytes = ConsumeBufferBytes(buf);
        return bytes.Length == 0 ? string.Empty : Encoding.UTF8.GetString(bytes);
    }

    private string? ConsumeBufferUtf8OrNull(NanocellBuffer buf)
    {
        if (buf.Ptr is null)
            return null;
        return ConsumeBufferUtf8(buf);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_libraryHandle == 0, this);
    }

    private static nint GetExport(nint handle, string name) =>
        NativeLibrary.GetExport(handle, name);

    private static IEnumerable<string> EnumerateLibraryCandidates(string? configuredPath, string? dataDirectory, string fileName, string rid)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string trimmed = configuredPath.Trim();
            yield return trimmed;
            yield return Path.Combine(trimmed, fileName);
            yield return Path.Combine(trimmed, rid, fileName);
        }

        string? envPath = Environment.GetEnvironmentVariable("SHINANO_NANOCELL_FFI");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            yield return envPath.Trim();
            yield return Path.Combine(envPath.Trim(), fileName);
        }

        string? pluginDir = Path.GetDirectoryName(typeof(NanocellNative).Assembly.Location);
        if (!string.IsNullOrWhiteSpace(pluginDir))
        {
            yield return Path.Combine(pluginDir, fileName);
            yield return Path.Combine(pluginDir, "assets", "native", rid, fileName);
            yield return Path.Combine(pluginDir, "runtimes", rid, "native", fileName);
        }

        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            yield return Path.Combine(dataDirectory, "nanocell", rid, fileName);
            yield return Path.Combine(dataDirectory, "nanocell", fileName);
        }

        string baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, fileName);
        yield return Path.Combine(baseDir, "runtimes", rid, "native", fileName);

        // 本地联调便利：向上逐层探测同级 ../nanocell/target/{release,debug}/<fileName>。
        foreach (string root in GetAncestorDirectories(pluginDir, baseDir))
        {
            yield return Path.Combine(root, "nanocell", "target", "release", fileName);
            yield return Path.Combine(root, "nanocell", "target", "debug", fileName);
        }
    }

    private static IEnumerable<string> EnumerateWasmDirCandidates(string? configuredPath, string? dataDirectory)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
            yield return configuredPath.Trim();

        string? envDir = Environment.GetEnvironmentVariable("SHINANO_NANOCELL_WASM_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
            yield return envDir.Trim();

        string? pluginDir = Path.GetDirectoryName(typeof(NanocellNative).Assembly.Location);
        if (!string.IsNullOrWhiteSpace(pluginDir))
        {
            yield return Path.Combine(pluginDir, "assets", "nanocell-wasm");
            yield return Path.Combine(pluginDir, "wasm");
        }

        if (!string.IsNullOrWhiteSpace(dataDirectory))
            yield return Path.Combine(dataDirectory, "nanocell", "wasm");

        string baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, "nanocell-wasm");

        foreach (string root in GetAncestorDirectories(pluginDir, baseDir))
            yield return Path.Combine(root, "nanocell", "packages", "runtime-brush", "wasm");
    }

    private static IEnumerable<string> GetAncestorDirectories(string? startA, string? startB)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        string?[] starts = [startA, startB];
        foreach (string? start in starts)
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            DirectoryInfo? dir = new(start);
            for (int depth = 0; dir is not null && depth < 7; depth++, dir = dir.Parent)
            {
                if (seen.Add(dir.FullName))
                    yield return dir.FullName;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NanocellBuffer
    {
        public byte* Ptr;
        public nuint Len;
        public nuint Cap;
    }
}

/// <summary>挂接在单个沙箱会话上的托管回调分发器，供 Rust 侧 PTC 与受控外部工具同步回调。</summary>
internal sealed class NanocellCallbackDispatcher
{
    public required NanocellNative Native { get; init; }
    public required Func<string, byte[]?, NanocellHostToolReply> HandlePtc { get; init; }
    public required Func<string, NanocellHostToolReply> HandleStaged { get; init; }
}
