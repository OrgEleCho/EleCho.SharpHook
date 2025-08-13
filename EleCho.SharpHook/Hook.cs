using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Diagnostics.Runtime;

namespace EleCho.SharpHook;

#if NETCOREAPP
[SupportedOSPlatform("windows")] // 暂时只支持 win-x86 win-x64
#endif
public static unsafe class Hook
{
    private static readonly Dictionary<MethodBase, HookInfo> _hookList = new();

    private static readonly object _lock = new object();
    private static bool _initialized = false;

    private static DataTarget? _dataTarget;
    private static ClrInfo? _clrInfo;
    private static ClrRuntime? _clrRuntime;

#if NETFRAMEWORK
    private delegate void MH_InitializeDelegate();
    private delegate void MH_CreateHookDelegate(nint pTarget, nint pDetour, out nint ppOriginal);
    private delegate void MH_EnableHookDelegate(nint pTarget);
    private delegate void MH_RemoveHookDelegate(nint pTarget);
    private static MH_InitializeDelegate? MH_Initialize;
    private static MH_CreateHookDelegate? MH_CreateHook;
    private static MH_EnableHookDelegate? MH_EnableHook;
    private static MH_RemoveHookDelegate? MH_RemoveHook;
#else
    private static delegate* unmanaged<void> MH_Initialize;
    private static delegate* unmanaged<nint, nint, out nint, void> MH_CreateHook;
    private static delegate* unmanaged<nint, void> MH_EnableHook;
    private static delegate* unmanaged<nint, void> MH_RemoveHook;
#endif

#if NETFRAMEWORK
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadLibraryW(string lpFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
    private static extern nint GetProcAddress(nint hModule, string lpProcName);
#endif

    [MemberNotNull(nameof(_dataTarget), nameof(_clrInfo), nameof(_clrRuntime), nameof(MH_Initialize), nameof(MH_CreateHook), nameof(MH_EnableHook), nameof(MH_RemoveHook))]
#pragma warning disable CS8774 // Member must have a non-null value when exiting.
    public static void ThrowIfNotInitialized()
    {
        if (_dataTarget is null || _clrInfo is null || _clrRuntime is null)
        {
            throw new InvalidOperationException("The hook system is not properly initialized. Ensure that Initialize() has been called successfully.");
        }
        if (MH_Initialize == null || MH_CreateHook == null || MH_EnableHook == null || MH_RemoveHook == null)
        {
            throw new InvalidOperationException("Required MinHook functions are not loaded. Initialization might have failed.");
        }
    }
#pragma warning restore CS8774 // Member must have a non-null value when exiting.

    public static void Initialize()
    {
        if (_initialized)
            return;

        lock (_lock)
        {
            // DataTarget在Linux的子线程上初始化可能会崩溃 https://github.com/microsoft/clrmd/issues/1282
#if NETFRAMEWORK
            using (var process = Process.GetCurrentProcess())
                _dataTarget = DataTarget.AttachToProcess(process.Id, false);
#elif NETCOREAPP
            Debug.Assert(OperatingSystem.IsWindows() || Environment.CurrentManagedThreadId == 1);
            _dataTarget = DataTarget.AttachToProcess(Environment.ProcessId, false);
#else
            throw new NotSupportedException();
#endif
            _clrInfo = _dataTarget.ClrVersions.First(v => Environment.Version.Major == v.Version.Major);
            _clrRuntime = _clrInfo.CreateRuntime();

            string arch = Environment.Is64BitProcess ? "x64" : "x86";
            var minHookLibraryName = $"MinHook.{arch}.dll";
#if NETFRAMEWORK
            var minHookLibrary = LoadLibraryW(minHookLibraryName);
#else
            var minHookLibrary = NativeLibrary.Load(minHookLibraryName);
#endif
            if (minHookLibrary == 0)
            {
#if NETFRAMEWORK
                minHookLibrary = LoadLibraryW("MinHook.dll");
#else
                minHookLibrary = NativeLibrary.Load("minHookLibraryName");
#endif
            }
            if (minHookLibrary == 0)
            {
                throw new DllNotFoundException($"MinHook.{arch}.dll or MinHook.dll not found.");
            }

#if NETFRAMEWORK
            MH_Initialize = Marshal.GetDelegateForFunctionPointer<MH_InitializeDelegate>(GetProcAddress(minHookLibrary, nameof(MH_Initialize)));
            MH_CreateHook = Marshal.GetDelegateForFunctionPointer<MH_CreateHookDelegate>(GetProcAddress(minHookLibrary, nameof(MH_CreateHook)));
            MH_EnableHook = Marshal.GetDelegateForFunctionPointer<MH_EnableHookDelegate>(GetProcAddress(minHookLibrary, nameof(MH_EnableHook)));
            MH_RemoveHook = Marshal.GetDelegateForFunctionPointer<MH_RemoveHookDelegate>(GetProcAddress(minHookLibrary, nameof(MH_RemoveHook)));
#else
            MH_Initialize = (delegate* unmanaged<void>)NativeLibrary.GetExport(minHookLibrary, nameof(MH_Initialize));
            MH_CreateHook = (delegate* unmanaged<nint, nint, out nint, void>)NativeLibrary.GetExport(minHookLibrary, nameof(MH_CreateHook));
            MH_EnableHook = (delegate* unmanaged<nint, void>)NativeLibrary.GetExport(minHookLibrary, nameof(MH_EnableHook));
            MH_RemoveHook = (delegate* unmanaged<nint, void>)NativeLibrary.GetExport(minHookLibrary, nameof(MH_RemoveHook));
#endif

            if (MH_CreateHook == null || MH_CreateHook == null || MH_EnableHook == null || MH_RemoveHook == null)
            {
                throw new InvalidOperationException("Failed to load required MinHook functions.");
            }

            MH_Initialize();

            _initialized = true;
        }
    }

    public static bool ReplaceMethod(MethodBase targetMethod, MethodBase hookMethod, MethodBase originalMethod)
    {
        ThrowIfNotInitialized();

        RuntimeHelpers.PrepareMethod(targetMethod.MethodHandle);
        RuntimeHelpers.PrepareMethod(hookMethod.MethodHandle);
        RuntimeHelpers.PrepareMethod(originalMethod.MethodHandle);

        lock (_lock)
        {
            _clrRuntime.DataTarget.DataReader.FlushCachedData();
            _clrRuntime.FlushCachedData();

            var targetClrMethod = _clrRuntime.GetMethodByHandle((ulong)targetMethod.MethodHandle.Value);
            var hookClrMethod = _clrRuntime.GetMethodByHandle((ulong)hookMethod.MethodHandle.Value);
            var originalClrMethod = _clrRuntime.GetMethodByHandle((ulong)originalMethod.MethodHandle.Value);

            if (targetClrMethod is null || hookClrMethod is null || originalClrMethod is null)
            {
                return false;
            }
            if (targetClrMethod.CompilationType == MethodCompilationType.None || hookClrMethod.CompilationType == MethodCompilationType.None || originalClrMethod.CompilationType == MethodCompilationType.None)
            {
                return false;
            }
            if (targetClrMethod.NativeCode == 0 || hookClrMethod.NativeCode == 0 || originalClrMethod.NativeCode == 0 || 
                targetClrMethod.NativeCode == 0xFFFFFFFFFFFFFFFF || hookClrMethod.NativeCode == 0xFFFFFFFFFFFFFFFF || originalClrMethod.NativeCode == 0xFFFFFFFFFFFFFFFF)
            {
                return false;
            }
            if (targetClrMethod.HotColdInfo.HotSize == 0 || hookClrMethod.HotColdInfo.HotSize == 0 || originalClrMethod.HotColdInfo.HotSize == 0)
            {
                return false;
            }

            // target -> hook -> out targetOriginalPtr
            // origianl -> targetOriginalPtr -> out _
            MH_CreateHook((nint)targetClrMethod.NativeCode, (nint)hookClrMethod.NativeCode, out var targetOriginalPtr);
            if (targetOriginalPtr == 0)
            {
                return false;
            }
            MH_CreateHook((nint)originalClrMethod.NativeCode, targetOriginalPtr, out var originalOriginalPtr);
            if (originalOriginalPtr == 0)
            {
                MH_RemoveHook((nint)targetClrMethod.NativeCode);
                return false;
            }

            MH_EnableHook((nint)targetClrMethod.NativeCode);
            MH_EnableHook((nint)originalClrMethod.NativeCode);

            _hookList.Add(targetMethod, new HookInfo(
                TargetMethod: targetMethod,
                HookMethod: hookMethod,
                OriginalMethod: originalMethod,
                TargetMethodNativeCodePointer: (nint)targetClrMethod.NativeCode,
                HookMethodNativeCodePointer: (nint)hookClrMethod.NativeCode,
                OriginalMethodNativeCodePointer: (nint)originalClrMethod.NativeCode
            ));
        }

        return true;
    }

    public static bool RestoreMethod(MethodBase targetMethod)
    {
        ThrowIfNotInitialized();
        lock (_lock)
        {
#if NETCOREAPP2_0_OR_GREATER
            if (_hookList.Remove(targetMethod, out var hookInfo))
            {
                MH_RemoveHook(hookInfo.TargetMethodNativeCodePointer);
                MH_RemoveHook(hookInfo.OriginalMethodNativeCodePointer);
                return true;
            }
#else
            if (_hookList.TryGetValue(targetMethod, out var hookInfo))
            {
                MH_RemoveHook!(hookInfo.TargetMethodNativeCodePointer);
                MH_RemoveHook!(hookInfo.OriginalMethodNativeCodePointer);
                _hookList.Remove(targetMethod);
                return true;
            }
#endif

        }
        return false;
    }
}

internal record HookInfo(MethodBase TargetMethod, MethodBase HookMethod, MethodBase OriginalMethod, nint TargetMethodNativeCodePointer, nint HookMethodNativeCodePointer, nint OriginalMethodNativeCodePointer);
