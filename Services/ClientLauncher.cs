using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace JuChuang.Services;

public sealed record WeChatLaunchResult(
    bool Success,
    int? ProcessId,
    bool UsedMultiInstanceBypass,
    string Strategy,
    int? Win32Error = null);

public static class ClientLauncher
{
    private static readonly string[] WeChatProcessNames = ["Weixin", "WeChat"];

    // EV多聊 1.1.9 静态分析中确认的微信 4.x 单实例 Mutex。
    // 只在已经存在微信进程时尝试短时调整 DACL；失败则回退普通启动。
    private const string WeChatInstanceMutexName = "XWeChat_App_Instance_Identity_Mutex_Name";
    private const uint MutexDaclAccess = 0x00060000; // READ_CONTROL | WRITE_DAC
    private const uint MutexSyncModifyAccess = 0x00100001; // SYNCHRONIZE | MUTEX_MODIFY_STATE
    private const uint DaclSecurityInformation = 0x00000004;
    private const int SeKernelObject = 6;
    private const uint AclRevision = 2;
    private const int WinWorldSid = 1;
    private const int SecurityMaxSidSize = 68;
    private static readonly object MutexBypassLock = new();
    private static readonly string[] AllowedRegistryValueNames =
    [
        "", "InstallPath", "InstallLocation", "Path", "ExecutablePath", "WeixinPath", "WeChatPath", "DisplayIcon"
    ];

    public static string? FindWeChatExecutable(string? configuredPath)
    {
        if (IsExecutable(configuredPath))
        {
            return configuredPath;
        }

        foreach (var processName in WeChatProcessNames)
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(processName); }
            catch { continue; }
            string? foundPath = null;
            try
            {
                foreach (var process in processes)
                {
                    if (foundPath is not null) continue;
                    try
                    {
                        var runningPath = process.MainModule?.FileName;
                        if (IsAllowedWeChatExecutablePath(runningPath))
                        {
                            foundPath = runningPath;
                        }
                    }
                    catch
                    {
                        // Some packaged processes do not expose MainModule to this process.
                    }
                }
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }
            if (foundPath is not null) return foundPath;
        }

        foreach (var registryPath in FindRegistryCandidates())
        {
            if (IsExecutable(registryPath))
            {
                return registryPath;
            }
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        string[] commonPaths =
        [
            Path.Combine(programFiles, "Tencent", "Weixin", "Weixin.exe"),
            Path.Combine(programFiles, "Tencent", "WeChat", "WeChat.exe"),
            Path.Combine(programFilesX86, "Tencent", "Weixin", "Weixin.exe"),
            Path.Combine(programFilesX86, "Tencent", "WeChat", "WeChat.exe"),
            Path.Combine(localAppData, "Tencent", "Weixin", "Weixin.exe"),
            Path.Combine(localAppData, "Tencent", "WeChat", "WeChat.exe")
        ];

        return commonPaths.FirstOrDefault(IsExecutable);
    }

    /// <summary>
    /// 启动一个新的微信进程。
    ///
    /// 当已经存在微信进程时，优先使用 EV 多聊同类思路：
    /// 短时修改微信单实例 Mutex 的 DACL，使新进程越过单实例检测；
    /// CreateProcessW 成功并给子进程留出初始化时间后立即恢复原 DACL。
    ///
    /// 此处不修改微信 EXE、不注入 DLL、不修改登录配置。
    /// </summary>
    public static WeChatLaunchResult StartWeChat(string executablePath) => StartWeChat(executablePath, null);

    internal static WeChatLaunchResult StartWeChat(string executablePath, WeChatLaunchTrace? trace)
    {
        trace?.Record("launch-begin");
        if (!IsExecutable(executablePath))
        {
            throw new FileNotFoundException("微信客户端不存在。", executablePath);
        }

        var hasExistingWeChat = HasRunningWeChatProcess();
        trace?.Record(hasExistingWeChat ? "existing-process-found" : "first-process");
        if (hasExistingWeChat)
        {
            if (_mutexDaclDegraded)
            {
                DiagnosticLogService.WriteActivityEvent("wechat-launch-blocked-dacl-degraded");
                throw new InvalidOperationException(
                    "微信多开保护已降级（上次单实例互斥量访问控制未能恢复），已暂停自动重试启动；请先退出全部微信后重试。");
            }
            var bypassResult = TryStartWeChatWithMutexBypass(executablePath, trace);
            if (bypassResult is not null)
            {
                return bypassResult;
            }
        }

        return StartWeChatProcess(
            executablePath,
            usedMultiInstanceBypass: false,
            strategy: hasExistingWeChat ? "CreateProcessW-Fallback" : "CreateProcessW-Normal",
            trace: trace);
    }

    public static void StartWhatsApp()
    {
        var neutralWorkingDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        try
        {
            using var started = Process.Start(new ProcessStartInfo
            {
                FileName = "whatsapp:",
                WorkingDirectory = neutralWorkingDir,
                UseShellExecute = true
            });
        }
        catch
        {
            using var fallback = Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "shell:AppsFolder\\5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App",
                WorkingDirectory = neutralWorkingDir,
                UseShellExecute = true
            });
        }
    }

    // 多开策略的每个失败点都会让调用方悄悄回退到普通启动；记录下是哪一步失败，
    // 否则用户反馈“多开不生效”时无从判断原因。
    private static volatile bool _mutexDaclDegraded;
    public static bool IsMutexDaclDegraded => _mutexDaclDegraded;

    /// <summary>
    /// Detects and clears a leftover single-ACE Everyone Deny (SYNCHRONIZE | MUTEX_MODIFY_STATE)
    /// DACL on WeChat's instance mutex left behind if JNest crashed mid-launch (T6).
    /// </summary>
    public static bool RecoverStaleWeChatMutexDacl()
    {
        lock (MutexBypassLock)
        {
            var mutexHandle = IntPtr.Zero;
            var sd = IntPtr.Zero;
            try
            {
                mutexHandle = OpenExistingMutex(WeChatInstanceMutexName);
                if (mutexHandle == IntPtr.Zero) return false;

                var err = GetSecurityInfo(
                    mutexHandle, SeKernelObject, DaclSecurityInformation,
                    out _, out _, out var dacl, out _, out sd);
                if (err != 0 || dacl == IntPtr.Zero) return false;

                if (!IsStaleDenyEveryoneDacl(dacl)) return false;

                // Clear the polluted Deny DACL by restoring an unrestricted null DACL so
                // WeChat can open its mutex normally again.
                var resetErr = SetSecurityInfo(
                    mutexHandle, SeKernelObject, DaclSecurityInformation,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (resetErr == 0)
                {
                    _mutexDaclDegraded = false;
                    DiagnosticLogService.WriteActivityEvent("mutex-dacl-stale-recovered");
                    return true;
                }

                _mutexDaclDegraded = true;
                DiagnosticLogService.WriteActivityEvent($"mutex-dacl-stale-recover-failed:{resetErr}");
                return false;
            }
            catch (Exception ex)
            {
                DiagnosticLogService.WriteActivityEvent($"mutex-dacl-stale-recover-exception:{ex.GetType().Name}");
                return false;
            }
            finally
            {
                if (sd != IntPtr.Zero) _ = LocalFree(sd);
                if (mutexHandle != IntPtr.Zero) _ = CloseHandle(mutexHandle);
            }
        }
    }

    private static bool IsStaleDenyEveryoneDacl(IntPtr dacl)
    {
        var sizeInfo = new ACL_SIZE_INFORMATION();
        if (!GetAclInformation(dacl, ref sizeInfo, (uint)Marshal.SizeOf<ACL_SIZE_INFORMATION>(), AclSizeInformationClass))
            return false;
        if (sizeInfo.AceCount != 1) return false;
        if (!GetAce(dacl, 0, out var acePtr) || acePtr == IntPtr.Zero) return false;
        var aceType = Marshal.ReadByte(acePtr, 0);
        if (aceType != AccessDeniedAceType) return false;
        var mask = unchecked((uint)Marshal.ReadInt32(acePtr, 4));
        if (mask != MutexSyncModifyAccess) return false;

        // Verify the ACE SID is specifically WinWorldSid (Everyone) before touching the DACL (R4).
        var everyoneSid = Marshal.AllocHGlobal(SecurityMaxSidSize);
        try
        {
            uint sidSize = SecurityMaxSidSize;
            if (!CreateWellKnownSid(WinWorldSid, IntPtr.Zero, everyoneSid, ref sidSize))
                return false;
            var aceSidPtr = IntPtr.Add(acePtr, 8);
            return EqualSid(aceSidPtr, everyoneSid);
        }
        finally
        {
            Marshal.FreeHGlobal(everyoneSid);
        }
    }

    private static WeChatLaunchResult? LogBypassFailure(string stage)
    {
        DiagnosticLogService.WriteActivityEvent($"mutex-bypass-failed:{stage}");
        return null;
    }

    private static WeChatLaunchResult? TryStartWeChatWithMutexBypass(string executablePath, WeChatLaunchTrace? trace)
    {
        if (_mutexDaclDegraded)
        {
            return LogBypassFailure("degraded-prior-restore-failure");
        }

        // First heal any stale Deny ACE left by a prior crash so we never snapshot
        // a polluted DACL as originalDacl (T6).
        RecoverStaleWeChatMutexDacl();
        if (_mutexDaclDegraded)
        {
            return LogBypassFailure("degraded-after-recovery");
        }

        lock (MutexBypassLock)
        {
        IntPtr mutexHandle = IntPtr.Zero;
        IntPtr originalSecurityDescriptor = IntPtr.Zero;
        IntPtr originalDacl = IntPtr.Zero;
        IntPtr everyoneSid = IntPtr.Zero;
        IntPtr denyAcl = IntPtr.Zero;
        var daclChanged = false;
        var unwindingException = false;
        WeChatLaunchResult? launchedResult = null;
        uint restoreFailure = 0;

        try
        {
            // Only touch an existing WeChat mutex. CreateMutexW could create a
            // new object during a boot race and change the wrong DACL.
            mutexHandle = OpenExistingMutex(WeChatInstanceMutexName);
            if (mutexHandle == IntPtr.Zero)
            {
                return LogBypassFailure($"OpenMutexW:{Marshal.GetLastWin32Error()}");
            }

            var getSecurityResult = GetSecurityInfo(
                mutexHandle,
                SeKernelObject,
                DaclSecurityInformation,
                out _,
                out _,
                out originalDacl,
                out _,
                out originalSecurityDescriptor);
            if (getSecurityResult != 0 || originalSecurityDescriptor == IntPtr.Zero)
            {
                return LogBypassFailure("GetSecurityInfo");
            }

            everyoneSid = Marshal.AllocHGlobal(SecurityMaxSidSize);
            uint sidSize = SecurityMaxSidSize;
            if (!CreateWellKnownSid(WinWorldSid, IntPtr.Zero, everyoneSid, ref sidSize))
            {
                return LogBypassFailure("CreateWellKnownSid");
            }

            var sidLength = GetLengthSid(everyoneSid);
            if (sidLength <= 0)
            {
                return LogBypassFailure("GetLengthSid");
            }

            // ACL header (8) + ACCESS_DENIED_ACE without SidStart payload (8)
            // + complete SID length. Add a little alignment room.
            var aclSize = checked((uint)(16 + sidLength + 8));
            denyAcl = Marshal.AllocHGlobal((int)aclSize);
            if (!InitializeAcl(denyAcl, aclSize, AclRevision))
            {
                return LogBypassFailure("InitializeAcl");
            }

            // Deny only SYNCHRONIZE | MUTEX_MODIFY_STATE (never READ_CONTROL | WRITE_DAC)
            // so even if JNest crashes mid-launch, the mutex DACL remains recoverable.
            if (!AddAccessDeniedAce(denyAcl, AclRevision, MutexSyncModifyAccess, everyoneSid))
            {
                return LogBypassFailure("AddAccessDeniedAce");
            }

            var setSecurityResult = SetSecurityInfo(
                mutexHandle,
                SeKernelObject,
                DaclSecurityInformation,
                IntPtr.Zero,
                IntPtr.Zero,
                denyAcl,
                IntPtr.Zero);
            if (setSecurityResult != 0)
            {
                return LogBypassFailure("SetSecurityInfo");
            }

            daclChanged = true;
            trace?.Record("mutex-ready");

            // SetSecurityInfo has completed the DACL change before returning.
            // Start immediately; the post-create hold still protects WeChat's
            // early single-instance check until its new process has initialized.

            launchedResult = StartWeChatProcess(
                executablePath,
                usedMultiInstanceBypass: true,
                strategy: "MutexDacl+CreateProcessW",
                trace: trace);

            // Wait dynamically for the new WeChat process to survive past early
            // single-instance checks (or fail fast if it exited immediately) (T6).
            if (launchedResult.ProcessId is int launchedPid
                && !WaitForBypassProcessSurvival(launchedPid, maxWaitMs: 2500))
            {
                DiagnosticLogService.WriteActivityEvent(
                    $"mutex-bypass-process-exited-early pid={launchedPid}");
                throw new InvalidOperationException("新启动的微信进程在初始化阶段提前退出，请稍后重试。");
            }
            return launchedResult;
        }
        catch (Exception exception)
        {
            // Once a process exists, never silently create another one through
            // the normal fallback after a later error.
            if (launchedResult is not null)
            {
                unwindingException = true;
                throw;
            }
            return LogBypassFailure($"exception:{exception.GetType().Name}");
        }
        finally
        {
            if (daclChanged
                && mutexHandle != IntPtr.Zero
                && originalSecurityDescriptor != IntPtr.Zero)
            {
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    try
                    {
                        restoreFailure = SetSecurityInfo(
                            mutexHandle,
                            SeKernelObject,
                            DaclSecurityInformation,
                            IntPtr.Zero,
                            IntPtr.Zero,
                            originalDacl,
                            IntPtr.Zero);
                    }
                    catch (Exception exception)
                    {
                        restoreFailure = 1;
                        DiagnosticLogService.WriteActivityEvent(
                            $"mutex-bypass-restore-exception:{exception.GetType().Name}");
                    }
                    if (restoreFailure == 0)
                    {
                        trace?.Record(attempt == 1 ? "mutex-restored" : "mutex-restored-after-retry");
                        break;
                    }
                    if (attempt < 3) Thread.Sleep(25);
                }
            }

            if (denyAcl != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(denyAcl);
            }

            if (everyoneSid != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(everyoneSid);
            }

            if (originalSecurityDescriptor != IntPtr.Zero)
            {
                _ = LocalFree(originalSecurityDescriptor);
            }

            if (mutexHandle != IntPtr.Zero)
            {
                _ = CloseHandle(mutexHandle);
            }

            if (restoreFailure != 0)
            {
                _mutexDaclDegraded = true;
                DiagnosticLogService.WriteActivityEvent($"mutex-bypass-restore-failed:{restoreFailure}");
                if (!unwindingException)
                {
                    throw new Win32Exception(unchecked((int)restoreFailure),
                        "微信多开已启动，但单实例对象的访问控制未能恢复；已暂停自动多开重试，请退出微信后重试。");
                }
            }
        }
        }
    }

    private static WeChatLaunchResult StartWeChatProcess(
        string executablePath,
        bool usedMultiInstanceBypass,
        string strategy,
        WeChatLaunchTrace? trace)
    {
        var startupInfo = new STARTUPINFO
        {
            cb = Marshal.SizeOf<STARTUPINFO>()
        };

        var workingDirectory = Path.GetDirectoryName(executablePath);
        if (!CreateProcessW(
                executablePath,
                null,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                0,
                IntPtr.Zero,
                string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory,
                ref startupInfo,
                out var processInformation))
        {
            var error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error, $"无法启动微信（{strategy}）。");
        }

        try
        {
            trace?.RecordProcessCreated(unchecked((int)processInformation.dwProcessId));
            return new WeChatLaunchResult(
                true,
                unchecked((int)processInformation.dwProcessId),
                usedMultiInstanceBypass,
                strategy);
        }
        finally
        {
            if (processInformation.hThread != IntPtr.Zero)
            {
                _ = CloseHandle(processInformation.hThread);
            }

            if (processInformation.hProcess != IntPtr.Zero)
            {
                _ = CloseHandle(processInformation.hProcess);
            }
        }
    }

    internal static IntPtr OpenExistingMutex(string name)
        => OpenMutexW(MutexDaclAccess, false, name);

    private static bool HasRunningWeChatProcess()
    {
        foreach (var processName in WeChatProcessNames)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(processName);
            }
            catch
            {
                continue;
            }

            if (processes.Length == 0)
            {
                continue;
            }

            foreach (var process in processes)
            {
                process.Dispose();
            }

            return true;
        }

        return false;
    }

    private static IEnumerable<string> FindRegistryCandidates()
    {
        string[] subKeys =
        [
            @"Software\Tencent\Weixin",
            @"Software\Tencent\WeChat"
        ];

        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                foreach (var subKey in subKeys)
                {
                    List<string>? discovered = null;
                    try
                    {
                        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                        using var key = baseKey.OpenSubKey(subKey);
                        if (key is null)
                        {
                            continue;
                        }

                        foreach (var valueName in AllowedRegistryValueNames)
                        {
                            if (key.GetValue(valueName) is not string rawValue || string.IsNullOrWhiteSpace(rawValue))
                            {
                                continue;
                            }

                            var value = Environment.ExpandEnvironmentVariables(rawValue.Trim('"'));
                            discovered ??= [];
                            if (value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            {
                                discovered.Add(value);
                            }
                            else
                            {
                                discovered.Add(Path.Combine(value, "Weixin.exe"));
                                discovered.Add(Path.Combine(value, "WeChat.exe"));
                            }
                        }
                    }
                    catch
                    {
                        // Registry access may be restricted by policy; fall back to common install paths.
                    }

                    if (discovered is not null)
                    {
                        foreach (var item in discovered)
                        {
                            yield return item;
                        }
                    }
                }
            }
        }
    }

    public static bool IsAllowedWeChatExecutablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var trimmed = path.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)
            || trimmed.StartsWith("//", StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(trimmed))
            return false;
        var fileName = Path.GetFileName(trimmed);
        if (!string.Equals(fileName, "Weixin.exe", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(fileName, "WeChat.exe", StringComparison.OrdinalIgnoreCase))
            return false;
        string fullPath;
        try { fullPath = Path.GetFullPath(trimmed); }
        catch { return false; }
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        return File.Exists(fullPath);
    }

    private static bool IsExecutable(string? path) => IsAllowedWeChatExecutablePath(path);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenMutexW(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        string lpName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder? lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(
        IntPtr handle,
        int objectType,
        uint securityInfo,
        out IntPtr owner,
        out IntPtr group,
        out IntPtr dacl,
        out IntPtr sacl,
        out IntPtr securityDescriptor);

    [DllImport("advapi32.dll")]
    private static extern uint SetSecurityInfo(
        IntPtr handle,
        int objectType,
        uint securityInfo,
        IntPtr owner,
        IntPtr group,
        IntPtr dacl,
        IntPtr sacl);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeAcl(IntPtr acl, uint aclLength, uint aclRevision);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddAccessDeniedAce(
        IntPtr acl,
        uint aceRevision,
        uint accessMask,
        IntPtr sid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateWellKnownSid(
        int wellKnownSidType,
        IntPtr domainSid,
        IntPtr sid,
        ref uint cbSid);

    private static bool WaitForBypassProcessSurvival(int processId, int maxWaitMs)
    {
        var sw = Stopwatch.StartNew();
        const int minHoldMs = 600;
        while (sw.ElapsedMilliseconds < maxWaitMs)
        {
            try
            {
                using var proc = Process.GetProcessById(processId);
                if (proc.HasExited) return false;
                if (sw.ElapsedMilliseconds >= minHoldMs && proc.MainWindowHandle != IntPtr.Zero)
                {
                    return true;
                }
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch
            {
                // Access denied or transient query error; keep waiting up to minHoldMs.
            }
            Thread.Sleep(80);
            if (sw.ElapsedMilliseconds >= 1400)
            {
                // Past early single-instance mutex check and still alive.
                try
                {
                    using var proc = Process.GetProcessById(processId);
                    if (!proc.HasExited) return true;
                }
                catch (ArgumentException) { return false; }
                catch { return true; }
            }
        }
        return true;
    }

    private const int AclSizeInformationClass = 2;
    private const byte AccessDeniedAceType = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct ACL_SIZE_INFORMATION
    {
        public uint AceCount;
        public uint AclBytesInUse;
        public uint AclBytesFree;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAclInformation(
        IntPtr pAcl,
        ref ACL_SIZE_INFORMATION pAclInformation,
        uint nAclInformationLength,
        int dwAclInformationClass);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAce(
        IntPtr pAcl,
        uint dwAceIndex,
        out IntPtr pAce);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EqualSid(IntPtr pSid1, IntPtr pSid2);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int GetLengthSid(IntPtr sid);
}
