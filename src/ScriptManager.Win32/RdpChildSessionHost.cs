using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Windows.Forms;
using Microsoft.Win32;
using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;

namespace ScriptManager.Win32;

/// <summary>
/// Hosts a local loopback RDP Child Session (ConnectToChildSession = true via MSTSCLib / mstscax.dll)
/// inside a dedicated native WinForms window running on its own STA UI thread.
/// Supports Show/Hide preview without throttling DWM rendering in the child session.
/// </summary>
public sealed class RdpChildSessionHost : IDisposable
{
    // MsTscAx.MsTscAx.10 (MsRdpClient9NotSafeForScripting) is universally present on Win10/11
    // and supports IMsRdpExtendedSettings.set_Property("ConnectToChildSession", true).
    private const string FallbackRdpClsid = "8B918B82-7985-4C24-89DF-C33AD2BBFBCD";

    private Thread? _staThread;
    private RdpHostForm? _form;
    private readonly ManualResetEventSlim _formReady = new(false);
    private bool _disposed;
    private bool _isDisconnecting;

    public ChildSessionConnectionState State { get; private set; } = ChildSessionConnectionState.Disconnected;

    /// <summary>The disconnect reason of the last unexpected disconnect (e.g. 516: socket connect failed), or null.</summary>
    public int? LastDisconnectReason { get; private set; }

    /// <summary>RDP disconnect reason 516 (disconnectReasonSocketConnectFailed).</summary>
    public const int SocketConnectFailedReason = 516;
    public bool IsDesktopReady { get; private set; }
    public bool IsPreviewVisible { get; private set; }

    public event Action<ChildSessionConnectionState, string>? StateChanged;
    public event Action<bool>? PreviewVisibilityChanged;

    public sealed record RdpLoopbackCredential(
        string UserName,
        string Password,
        bool SaveOnSuccess,
        string? LoadedFromTarget);

    public Task<RdpLoopbackCredential?> EnsureLoopbackCredentialAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (State == ChildSessionConnectionState.Connected && ChildSessionEnvironmentService.TryGetChildSessionId().HasValue)
        {
            return Task.FromResult<RdpLoopbackCredential?>(null);
        }

        if (TryReadSavedLoopbackCredential(out var savedUser, out var savedPass, out var target))
        {
            if (ShouldRejectBlankPassword(savedPass, IsBlankPasswordRemoteLogonBlocked()))
            {
                // A blank password saved while the policy was off no longer works: drop it.
                TryDeleteGenericCredential(ManagedLoopbackCredentialTarget);
                throw new BlankPasswordBlockedException();
            }

            return Task.FromResult<RdpLoopbackCredential?>(
                new RdpLoopbackCredential(savedUser, savedPass, SaveOnSuccess: false, LoadedFromTarget: target));
        }

        var (domain, userName) = ResolveCurrentRdpUser();
        var fullUserName = string.IsNullOrWhiteSpace(domain) ? userName : $"{domain}\\{userName}";
        var (caption, message) = BuildCredentialPromptText(domain);

        return Task.Run<RdpLoopbackCredential?>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var prompted = PromptForLockedUserCredential(fullUserName, caption, message);
            if (prompted is null)
            {
                throw new OperationCanceledException("已取消 Windows 子会话登录。", cancellationToken);
            }

            if (ShouldRejectBlankPassword(prompted.Value.Password, IsBlankPasswordRemoteLogonBlocked()))
            {
                throw new BlankPasswordBlockedException();
            }

            return new RdpLoopbackCredential(
                prompted.Value.UserName,
                prompted.Value.Password,
                SaveOnSuccess: prompted.Value.Save,
                LoadedFromTarget: null);
        }, cancellationToken);
    }

    public Task ConnectAsync(
        int width,
        int height,
        bool matchPrimary,
        bool showPreview = false,
        CancellationToken cancellationToken = default,
        RdpLoopbackCredential? credential = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EnsureHostThread();

        _form!.BeginInvoke(() =>
        {
            try
            {
                _isDisconnecting = false;
                IsDesktopReady = false;
                UpdateState(ChildSessionConnectionState.Connecting, "正在连接本地回环 RDP 子会话...");

                var targetWidth = width;
                var targetHeight = height;
                if (matchPrimary || targetWidth <= 0 || targetHeight <= 0)
                {
                    var bounds = Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
                    targetWidth = bounds.Width;
                    targetHeight = bounds.Height;
                }

                var reused = _form.ConnectChildSession(targetWidth, targetHeight, showPreview, credential);
                IsPreviewVisible = showPreview;
                PreviewVisibilityChanged?.Invoke(showPreview);
                if (reused)
                {
                    IsDesktopReady = true;
                    UpdateState(ChildSessionConnectionState.Connected, "复用已连接的本地回环 RDP 子会话。");
                }
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                UpdateState(ChildSessionConnectionState.Error, $"RDP 连接错误: {ex.Message}");
                tcs.TrySetException(ex);
            }
        });

        return tcs.Task.WaitAsync(cancellationToken);
    }

    public Task DisconnectAsync()
    {
        if (_form is null || _form.IsDisposed)
        {
            UpdateState(ChildSessionConnectionState.Disconnected, "Disconnected.");
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _form.BeginInvoke(() =>
            {
                try
                {
                    _isDisconnecting = true;
                    IsDesktopReady = false;
                    _form.DisconnectChildSession();
                    IsPreviewVisible = false;
                    PreviewVisibilityChanged?.Invoke(false);
                    UpdateState(ChildSessionConnectionState.Disconnected, "Child Session disconnected.");
                }
                catch (Exception ex)
                {
                    UpdateState(ChildSessionConnectionState.Error, $"Disconnect error: {ex.Message}");
                }
                finally
                {
                    tcs.TrySetResult();
                }
            });
        }
        catch
        {
            tcs.TrySetResult();
        }

        return tcs.Task;
    }

    public void SetPreviewVisible(bool visible)
    {
        if (_form is null || _form.IsDisposed)
            return;

        _form.BeginInvoke(() =>
        {
            _form.SetPreviewVisible(visible);
            IsPreviewVisible = visible;
            PreviewVisibilityChanged?.Invoke(visible);
        });
    }

    private void EnsureHostThread()
    {
        if (_staThread is { IsAlive: true } && _form is { IsDisposed: false })
            return;

        _formReady.Reset();
        _staThread = new Thread(() =>
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var clsid = ResolveBestRdpClsid();
            _form = new RdpHostForm(clsid);
            _form.DiagnosticLog += msg => UpdateState(State, msg);
            _form.RdpConnected += () => UpdateState(ChildSessionConnectionState.Connected, "本地回环 RDP 子会话已连接。");
            _form.RdpLoginComplete += () =>
            {
                IsDesktopReady = true;
                UpdateState(ChildSessionConnectionState.Connected, "子会话桌面已就绪。");
            };
            _form.RdpDisconnected += (reason, extReason, desc) =>
            {
                IsDesktopReady = false;
                IsPreviewVisible = false;
                PreviewVisibilityChanged?.Invoke(false);
                var detail = string.IsNullOrWhiteSpace(desc)
                    ? $"错误码 {reason} / 扩展码 {extReason}"
                    : $"错误码 {reason} / 扩展码 {extReason}: {desc}";
                var msg = _isDisconnecting
                    ? "子会话已断开连接。"
                    : $"子会话已断开（{detail}）。";
                LastDisconnectReason = _isDisconnecting ? null : reason;
                UpdateState(ChildSessionConnectionState.Disconnected, msg);
                if (!_isDisconnecting && reason == SocketConnectFailedReason)
                {
                    // Log what to check: the Child Session never reached the Remote Desktop service.
                    string state;
                    try { state = ChildSessionEnvironmentService.DescribeRdpServiceState(); }
                    catch (Exception ex) { state = ex.Message; }
                    UpdateState(ChildSessionConnectionState.Disconnected, $"连接失败诊断：{state}");
                }
            };
            _form.RdpFatalError += code =>
            {
                IsDesktopReady = false;
                UpdateState(ChildSessionConnectionState.Error, $"RDP 严重错误（错误码 {code}）。");
            };
            _form.UserHidPreview += () =>
            {
                IsPreviewVisible = false;
                PreviewVisibilityChanged?.Invoke(false);
            };

            // Force handle creation before signaling ready
            _ = _form.Handle;
            _formReady.Set();

            Application.Run(_form);
        })
        {
            IsBackground = true,
            Name = "ChildSession-RDP-STA"
        };

        _staThread.SetApartmentState(ApartmentState.STA);
        _staThread.Start();
        _formReady.Wait(TimeSpan.FromSeconds(10));
    }

    private void UpdateState(ChildSessionConnectionState state, string message)
    {
        State = state;
        StateChanged?.Invoke(state, message);
    }

    private static string ResolveBestRdpClsid()
    {
        // Prefer MsTscAx.MsTscAx.10 / 11 / 12 (MsRdpClient9..11 NotSafeForScripting)
        string[] progIds = ["MsTscAx.MsTscAx.10", "MsTscAx.MsTscAx.11", "MsTscAx.MsTscAx.12", "MsTscAx.MsTscAx.9"];
        foreach (var progId in progIds)
        {
            try
            {
                using var key = Registry.ClassesRoot.OpenSubKey($@"{progId}\CLSID");
                if (key?.GetValue(null) is string clsid && !string.IsNullOrWhiteSpace(clsid))
                {
                    return clsid.Trim('{', '}');
                }
            }
            catch
            {
                // Continue probing.
            }
        }
        return FallbackRdpClsid;
    }

    /// <summary>
    /// Resolves the RDP-compatible (Domain, UserName) for the current interactive Windows user.
    /// Handles Microsoft Accounts (MicrosoftAccount\email), Entra ID (AzureAD\upn), AD domain, and local accounts.
    /// </summary>
    public static (string? Domain, string UserName) ResolveCurrentRdpUser()
    {
        var rawUserName = Environment.UserName;
        var rawDomain = Environment.UserDomainName;

        var (isInternetIdentity, provider, principal) = TryGetInternetUserInfo(rawUserName);
        var upn = isInternetIdentity ? null : TryGetUserPrincipalName();

        return FormatRdpUser(isInternetIdentity, provider, principal, upn, rawDomain, rawUserName);
    }

    public static (string? Domain, string UserName) FormatRdpUser(
        bool isInternetIdentity,
        string? internetProvider,
        string? internetPrincipal,
        string? upn,
        string? userDomain,
        string userName)
    {
        if (isInternetIdentity && !string.IsNullOrWhiteSpace(internetPrincipal))
        {
            var provider = string.IsNullOrWhiteSpace(internetProvider) ? null : internetProvider.Trim();
            return (provider, internetPrincipal.Trim());
        }

        if (!string.IsNullOrWhiteSpace(upn) &&
            string.Equals(userDomain?.Trim(), "AzureAD", StringComparison.OrdinalIgnoreCase))
        {
            return ("AzureAD", upn.Trim());
        }

        var domain = string.IsNullOrWhiteSpace(userDomain) ? null : userDomain.Trim();
        var cleanUser = userName?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(domain) && !string.IsNullOrWhiteSpace(upn))
        {
            return (null, upn.Trim());
        }

        return (domain, cleanUser);
    }

    private static (bool IsInternetIdentity, string? Provider, string? Principal) TryGetInternetUserInfo(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
            return (false, null, null);

        var buf = IntPtr.Zero;
        try
        {
            const uint NERR_Success = 0;
            if (NetUserGetInfo(null, userName, 24, out buf) != NERR_Success || buf == IntPtr.Zero)
                return (false, null, null);

            var info = Marshal.PtrToStructure<USER_INFO_24>(buf);
            return (info.InternetIdentity, info.InternetProviderName, info.InternetPrincipalName);
        }
        catch
        {
            return (false, null, null);
        }
        finally
        {
            if (buf != IntPtr.Zero)
                _ = NetApiBufferFree(buf);
        }
    }

    private static string? TryGetUserPrincipalName()
    {
        try
        {
            const int NameUserPrincipal = 8;
            uint size = 256;
            var sb = new System.Text.StringBuilder((int)size);
            if (GetUserNameExW(NameUserPrincipal, sb, ref size) != 0 && sb.Length > 0)
            {
                return sb.ToString();
            }

            if (size > sb.Capacity && size <= 4096)
            {
                sb = new System.Text.StringBuilder((int)size);
                if (GetUserNameExW(NameUserPrincipal, sb, ref size) != 0 && sb.Length > 0)
                {
                    return sb.ToString();
                }
            }
        }
        catch
        {
            // Ignore when UPN is unavailable (e.g., local or Microsoft accounts).
        }

        return null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_24
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool InternetIdentity;
        public uint Flags;
        public string? InternetProviderName;
        public string? InternetPrincipalName;
        public IntPtr UserSid;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint NetUserGetInfo(string? servername, string username, uint level, out IntPtr bufptr);

    [DllImport("netapi32.dll")]
    private static extern uint NetApiBufferFree(IntPtr buffer);

    [DllImport("secur32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern byte GetUserNameExW(int nameFormat, System.Text.StringBuilder lpNameBuffer, ref uint nSize);

    private const string ManagedLoopbackCredentialTarget = "ok-script/child-session/localhost";
    private static readonly string[] SavedLoopbackCredentialTargets = ["TERMSRV/localhost", ManagedLoopbackCredentialTarget];

    /// <summary>
    /// True when Windows only allows blank-password local accounts to sign in at the console
    /// (Local Security Policy "Accounts: Limit local account use of blank passwords to console
    /// logon only", HKLM\SYSTEM\CurrentControlSet\Control\Lsa\LimitBlankPasswordUse). The Child
    /// Session is a loopback RDP logon, so such accounts are refused while this is on. Windows
    /// treats a missing value as on.
    /// </summary>
    public static bool IsBlankPasswordRemoteLogonBlocked()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Lsa");
            return EvaluateLimitBlankPasswordUseValue(key?.GetValue("LimitBlankPasswordUse"));
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Writes LimitBlankPasswordUse. Allowing blank-password remote logons lets passwordless
    /// local accounts start the Child Session, but also lets other devices on the network sign
    /// in to them over SMB and other network logons, so only call it after the user agreed.
    /// Requires administrator rights; takes effect without a restart.
    /// </summary>
    public static void SetBlankPasswordRemoteLogonAllowed(bool allowed)
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Lsa", writable: true)
            ?? throw new InvalidOperationException(@"HKLM\SYSTEM\CurrentControlSet\Control\Lsa not found.");
        key.SetValue("LimitBlankPasswordUse", allowed ? 0 : 1, RegistryValueKind.DWord);
    }

    public static bool EvaluateLimitBlankPasswordUseValue(object? rawValue) => rawValue switch
    {
        int value => value != 0,
        _ => true
    };

    public static bool ShouldRejectBlankPassword(string? password, bool blankPasswordRemoteLogonBlocked)
        => string.IsNullOrEmpty(password) && blankPasswordRemoteLogonBlocked;

    private static bool TryReadSavedLoopbackCredential(out string userName, out string password, out string matchedTarget)
    {
        foreach (var target in SavedLoopbackCredentialTargets)
        {
            // Only our own entry may hold a blank password (saved for a passwordless account).
            if (TryReadGenericCredential(target, out userName, out password,
                    allowEmptyPassword: target == ManagedLoopbackCredentialTarget))
            {
                matchedTarget = target;
                return true;
            }
        }

        userName = string.Empty;
        password = string.Empty;
        matchedTarget = string.Empty;
        return false;
    }

    public static (string Caption, string Message) BuildCredentialPromptText(string? domain)
    {
        if (string.Equals(domain?.Trim(), "MicrosoftAccount", StringComparison.OrdinalIgnoreCase))
        {
            return (Loc.Get("Child_CredCaptionMicrosoft"), Loc.Get("Child_CredMessageMicrosoft"));
        }

        if (string.Equals(domain?.Trim(), "AzureAD", StringComparison.OrdinalIgnoreCase))
        {
            return (Loc.Get("Child_CredCaptionAzureAd"), Loc.Get("Child_CredMessageAzureAd"));
        }

        return (Loc.Get("Child_CredCaptionLocal"), Loc.Get("Child_CredMessageLocal"));
    }

    private static (string UserName, string Password, bool Save)? PromptForLockedUserCredential(
        string lockedUserName,
        string caption,
        string message)
    {
        const uint CREDUIWIN_GENERIC = 0x00000001;
        const uint CREDUIWIN_CHECKBOX = 0x00000002;
        const uint CREDUIWIN_IN_CRED_ONLY = 0x00000020;
        const uint ERROR_SUCCESS = 0;
        const uint ERROR_CANCELLED = 1223;

        IntPtr inAuthBuffer = IntPtr.Zero;
        uint inAuthBufferSize = 0;
        IntPtr outAuthBuffer = IntPtr.Zero;
        uint outAuthBufferSize = 0;

        try
        {
            if (!string.IsNullOrWhiteSpace(lockedUserName))
            {
                CredPackAuthenticationBufferW(0, lockedUserName, string.Empty, IntPtr.Zero, ref inAuthBufferSize);
                if (inAuthBufferSize > 0)
                {
                    inAuthBuffer = Marshal.AllocHGlobal((int)inAuthBufferSize);
                    if (!CredPackAuthenticationBufferW(0, lockedUserName, string.Empty, inAuthBuffer, ref inAuthBufferSize))
                    {
                        Marshal.FreeHGlobal(inAuthBuffer);
                        inAuthBuffer = IntPtr.Zero;
                        inAuthBufferSize = 0;
                    }
                }
            }

            var uiInfo = new CREDUI_INFO
            {
                cbSize = Marshal.SizeOf<CREDUI_INFO>(),
                hwndParent = IntPtr.Zero,
                pszCaptionText = caption,
                pszMessageText = message,
                hbmBanner = IntPtr.Zero
            };

            uint authPackage = 0;
            bool save = true;
            uint flags = CREDUIWIN_GENERIC | CREDUIWIN_CHECKBOX;
            if (inAuthBuffer != IntPtr.Zero && inAuthBufferSize > 0)
            {
                flags |= CREDUIWIN_IN_CRED_ONLY;
            }

            uint result = CredUIPromptForWindowsCredentialsW(
                ref uiInfo,
                0,
                ref authPackage,
                inAuthBuffer,
                inAuthBufferSize,
                out outAuthBuffer,
                out outAuthBufferSize,
                ref save,
                flags);

            if (result == ERROR_CANCELLED)
            {
                return null;
            }

            if (result != ERROR_SUCCESS || outAuthBuffer == IntPtr.Zero || outAuthBufferSize == 0)
            {
                throw new InvalidOperationException($"Windows 凭据对话框失败 (错误码 {result})。");
            }

            uint userLen = 512;
            uint domainLen = 256;
            uint passLen = 512;
            var userSb = new System.Text.StringBuilder((int)userLen);
            var domainSb = new System.Text.StringBuilder((int)domainLen);
            var passSb = new System.Text.StringBuilder((int)passLen);

            if (!CredUnPackAuthenticationBufferW(
                0,
                outAuthBuffer,
                outAuthBufferSize,
                userSb,
                ref userLen,
                domainSb,
                ref domainLen,
                passSb,
                ref passLen))
            {
                throw new InvalidOperationException($"解析 Windows 凭据失败 (错误码 {Marshal.GetLastWin32Error()})。");
            }

            var finalUser = !string.IsNullOrWhiteSpace(lockedUserName)
                ? lockedUserName
                : (domainSb.Length > 0 ? $"{domainSb}\\{userSb}" : userSb.ToString());

            return (finalUser, passSb.ToString(), save);
        }
        finally
        {
            if (inAuthBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inAuthBuffer);
            }

            if (outAuthBuffer != IntPtr.Zero)
            {
                if (outAuthBufferSize > 0)
                {
                    var zeros = new byte[outAuthBufferSize];
                    Marshal.Copy(zeros, 0, outAuthBuffer, zeros.Length);
                }
                CoTaskMemFree(outAuthBuffer);
            }
        }
    }

    private static bool TryWriteGenericCredential(string target, string userName, string password)
    {
        // A blank password is allowed: it is saved for a passwordless local account when
        // Windows permits blank-password remote logons.
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(userName) || password is null)
            return false;

        const uint CRED_TYPE_GENERIC = 1;
        const uint CRED_PERSIST_LOCAL_MACHINE = 2;

        var passwordBytes = System.Text.Encoding.Unicode.GetBytes(password);
        var blobPtr = Marshal.AllocHGlobal(Math.Max(passwordBytes.Length, 1));
        try
        {
            Marshal.Copy(passwordBytes, 0, blobPtr, passwordBytes.Length);
            var cred = new CREDENTIAL
            {
                Flags = 0,
                Type = CRED_TYPE_GENERIC,
                TargetName = target,
                Comment = "OK-Manager Child Session loopback credential",
                CredentialBlobSize = (uint)passwordBytes.Length,
                CredentialBlob = passwordBytes.Length > 0 ? blobPtr : IntPtr.Zero,
                Persist = CRED_PERSIST_LOCAL_MACHINE,
                AttributeCount = 0,
                Attributes = IntPtr.Zero,
                TargetAlias = null,
                UserName = userName
            };

            return CredWriteW(ref cred, 0);
        }
        finally
        {
            var zeros = new byte[passwordBytes.Length];
            Marshal.Copy(zeros, 0, blobPtr, zeros.Length);
            Marshal.FreeHGlobal(blobPtr);
        }
    }

    private static bool TryDeleteGenericCredential(string target)
    {
        const uint CRED_TYPE_GENERIC = 1;
        return CredDeleteW(target, CRED_TYPE_GENERIC, 0);
    }

    private static bool TryReadGenericCredential(string target, out string userName, out string password, bool allowEmptyPassword = false)
    {
        userName = string.Empty;
        password = string.Empty;

        const uint CRED_TYPE_GENERIC = 1;
        const uint CRED_TYPE_DOMAIN_PASSWORD = 2;

        foreach (var credType in new[] { CRED_TYPE_GENERIC, CRED_TYPE_DOMAIN_PASSWORD })
        {
            if (!CredReadW(target, credType, 0, out var credPtr) || credPtr == IntPtr.Zero)
                continue;

            try
            {
                var cred = Marshal.PtrToStructure<CREDENTIAL>(credPtr);
                userName = cred.UserName ?? string.Empty;
                if (cred.CredentialBlob != IntPtr.Zero && cred.CredentialBlobSize > 0)
                {
                    var bytes = new byte[cred.CredentialBlobSize];
                    Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
                    // Windows Credential Manager stores Generic/Domain passwords as UTF-16LE (or UTF-8 if odd length).
                    password = (bytes.Length % 2 == 0)
                        ? System.Text.Encoding.Unicode.GetString(bytes).TrimEnd('\0')
                        : System.Text.Encoding.UTF8.GetString(bytes).TrimEnd('\0');
                }
                return !string.IsNullOrWhiteSpace(userName) && (allowEmptyPassword || !string.IsNullOrEmpty(password));
            }
            finally
            {
                CredFree(credPtr);
            }
        }

        return false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public uint Type;
        public string? TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDUI_INFO
    {
        public int cbSize;
        public IntPtr hwndParent;
        public string? pszMessageText;
        public string? pszCaptionText;
        public IntPtr hbmBanner;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(string target, uint type, uint reservedFlag, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW([In] ref CREDENTIAL userCredential, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern void CredFree(IntPtr buffer);

    [DllImport("credui.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint CredUIPromptForWindowsCredentialsW(
        ref CREDUI_INFO pUiInfo,
        uint dwAuthError,
        ref uint pulAuthPackage,
        IntPtr pvInAuthBuffer,
        uint ulInAuthBufferSize,
        out IntPtr ppvOutAuthBuffer,
        out uint pulOutAuthBufferSize,
        [MarshalAs(UnmanagedType.Bool)] ref bool pfSave,
        uint dwFlags);

    [DllImport("credui.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredPackAuthenticationBufferW(
        uint dwFlags,
        string pszUserName,
        string pszPassword,
        IntPtr pPackedCredentials,
        ref uint pcbPackedCredentials);

    [DllImport("credui.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredUnPackAuthenticationBufferW(
        uint dwFlags,
        IntPtr pAuthBuffer,
        uint cbAuthBuffer,
        System.Text.StringBuilder pszUserName,
        ref uint pcchMaxUserName,
        System.Text.StringBuilder pszDomainName,
        ref uint pcchMaxDomainName,
        System.Text.StringBuilder pszPassword,
        ref uint pcchMaxPassword);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_form is { IsDisposed: false })
            {
                _form.BeginInvoke(() =>
                {
                    _isDisconnecting = true;
                    _form.ForceCloseAndExit();
                });
            }
        }
        catch
        {
            // Ignore shutdown races.
        }

        _formReady.Dispose();
    }

    [ComImport]
    [Guid("302D8188-0052-4807-806A-362B628F9AC5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsRdpExtendedSettings
    {
        void set_Property([In, MarshalAs(UnmanagedType.BStr)] string bstrPropertyName, [In] ref object pVariant);
        object get_Property([In, MarshalAs(UnmanagedType.BStr)] string bstrPropertyName);
    }

    [ComImport]
    [Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IMsTscAxEvents
    {
        [DispId(1)] void OnConnecting();
        [DispId(2)] void OnConnected();
        [DispId(3)] void OnLoginComplete();
        [DispId(4)] void OnDisconnected(int discReason);
        [DispId(10)] void OnFatalError(int errorCode);
        [DispId(18)] void OnAuthenticationWarningDisplayed();
    }

    [ClassInterface(ClassInterfaceType.None)]
    private sealed class RdpEventSink : IMsTscAxEvents
    {
        private readonly Action _onConnecting;
        private readonly Action _onConnected;
        private readonly Action _onLoginComplete;
        private readonly Action<int> _onDisconnected;
        private readonly Action<int> _onFatalError;
        private readonly Action _onAuthWarning;

        public RdpEventSink(Action onConnecting, Action onConnected, Action onLoginComplete, Action<int> onDisconnected, Action<int> onFatalError, Action onAuthWarning)
        {
            _onConnecting = onConnecting;
            _onConnected = onConnected;
            _onLoginComplete = onLoginComplete;
            _onDisconnected = onDisconnected;
            _onFatalError = onFatalError;
            _onAuthWarning = onAuthWarning;
        }

        public void OnConnecting() => _onConnecting();
        public void OnConnected() => _onConnected();
        public void OnLoginComplete() => _onLoginComplete();
        public void OnDisconnected(int discReason) => _onDisconnected(discReason);
        public void OnFatalError(int errorCode) => _onFatalError(errorCode);
        public void OnAuthenticationWarningDisplayed() => _onAuthWarning();
    }

    private sealed class RdpAxHost : AxHost
    {
        private IConnectionPoint? _connectionPoint;
        private int _cookie;

        public RdpAxHost(string clsid) : base(clsid)
        {
        }

        public object Ocx => GetOcx() ?? throw new InvalidOperationException("RDP ActiveX control is not initialized.");

        public void AttachEvents(RdpEventSink sink)
        {
            DetachEvents();
            if (GetOcx() is IConnectionPointContainer cpc)
            {
                var eventsGuid = typeof(IMsTscAxEvents).GUID;
                cpc.FindConnectionPoint(ref eventsGuid, out _connectionPoint);
                _connectionPoint?.Advise(sink, out _cookie);
            }
        }

        public void DetachEvents()
        {
            if (_connectionPoint is not null && _cookie != 0)
            {
                try { _connectionPoint.Unadvise(_cookie); } catch { }
                _cookie = 0;
                _connectionPoint = null;
            }
        }

        protected override void Dispose(bool disposing)
        {
            DetachEvents();
            base.Dispose(disposing);
        }
    }

    private sealed class RdpHostForm : Form
    {
        private readonly string _clsid;
        private RdpAxHost _axHost;
        private readonly RdpEventSink _eventSink;
        private RdpLoopbackCredential? _activeCredential;
        private bool _allowClose;
        private System.Drawing.Point _lastVisibleLocation = new(80, 80);
        private System.Drawing.Size _lastVisibleSize = new(1280, 760);

        public event Action<string>? DiagnosticLog;
        public event Action? RdpConnected;
        public event Action? RdpLoginComplete;
        public event Action<int, int, string>? RdpDisconnected;
        public event Action<int>? RdpFatalError;
        public event Action? UserHidPreview;

        public RdpHostForm(string clsid)
        {
            _clsid = clsid;
            Text = "OK-Manager — Windows 子会话预览";
            StartPosition = FormStartPosition.Manual;
            Size = _lastVisibleSize;
            Location = new System.Drawing.Point(-32000, -32000);
            ShowInTaskbar = false;
            Opacity = 0;

            _axHost = CreateAxHost();

            _eventSink = new RdpEventSink(
                () => DiagnosticLog?.Invoke("RDP 事件: OnConnecting"),
                () =>
                {
                    if (_activeCredential is { SaveOnSuccess: true } toSave)
                    {
                        _activeCredential = null;
                        if (TryWriteGenericCredential(ManagedLoopbackCredentialTarget, toSave.UserName, toSave.Password))
                        {
                            DiagnosticLog?.Invoke($"已将本地子会话凭据保存到 Windows 凭据管理器（{ManagedLoopbackCredentialTarget}）。");
                        }
                        else
                        {
                            DiagnosticLog?.Invoke($"保存本地子会话凭据失败 (错误码 {Marshal.GetLastWin32Error()})。");
                        }
                    }
                    else
                    {
                        _activeCredential = null;
                    }
                    RdpConnected?.Invoke();
                },
                () => RdpLoginComplete?.Invoke(),
                reason =>
                {
                    _activeCredential = null;
                    int extReason = 0;
                    string desc = string.Empty;
                    try
                    {
                        dynamic rdp = _axHost.Ocx;
                        extReason = (int)rdp.ExtendedDisconnectReason;
                        desc = (string)rdp.GetErrorDescription((uint)reason, (uint)extReason);
                    }
                    catch { }
                    RdpDisconnected?.Invoke(reason, extReason, desc);
                },
                code =>
                {
                    _activeCredential = null;
                    RdpFatalError?.Invoke(code);
                },
                () =>
                {
                    // If our managed saved credential was rejected, remove the stale entry so
                    // the next connection prompts for a fresh password.
                    if (_activeCredential?.LoadedFromTarget == ManagedLoopbackCredentialTarget)
                    {
                        if (TryDeleteGenericCredential(ManagedLoopbackCredentialTarget))
                        {
                            DiagnosticLog?.Invoke($"已清除失效的本地子会话凭据（{ManagedLoopbackCredentialTarget}）。");
                        }
                    }
                    _activeCredential = null;
                    DiagnosticLog?.Invoke("RDP 事件: OnAuthenticationWarningDisplayed");
                });

            FormClosing += (_, e) =>
            {
                if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    SetPreviewVisible(false);
                    UserHidPreview?.Invoke();
                }
            };
        }

        private RdpAxHost CreateAxHost()
        {
            var host = new RdpAxHost(_clsid)
            {
                Dock = DockStyle.Fill
            };

            ((System.ComponentModel.ISupportInitialize)host).BeginInit();
            Controls.Add(host);
            ((System.ComponentModel.ISupportInitialize)host).EndInit();
            return host;
        }

        private void RecreateAxHost()
        {
            try
            {
                _axHost.DetachEvents();
                Controls.Remove(_axHost);
                _axHost.Dispose();
            }
            catch
            {
                // Best-effort cleanup of stale COM ActiveX control.
            }

            _axHost = CreateAxHost();
        }

        private short TryGetConnectedState()
        {
            try
            {
                dynamic rdp = _axHost.Ocx;
                return (short)rdp.Connected;
            }
            catch
            {
                return 0;
            }
        }

        public bool ConnectChildSession(int width, int height, bool showPreview, RdpLoopbackCredential? credential = null)
        {
            // Keep the host window active (not minimized) so DWM continues rendering in the Child Session.
            Show();
            SetPreviewVisible(showPreview);

            _axHost.CreateControl();

            var connectedState = TryGetConnectedState();
            if (connectedState == 1 && ChildSessionEnvironmentService.TryGetChildSessionId().HasValue)
            {
                _axHost.AttachEvents(_eventSink);
                DiagnosticLog?.Invoke("检测到本地回环 RDP 子会话已处于连接状态，直接复用当前会话。");
                return true;
            }

            if (connectedState != 0)
            {
                DiagnosticLog?.Invoke($"检测到 RDP 控件残留状态 (Connected={connectedState})，正在重建控件后重新连接...");
                try
                {
                    dynamic existingRdp = _axHost.Ocx;
                    existingRdp.Disconnect();
                }
                catch
                {
                    // Ignore disconnect errors before recreating the ActiveX control.
                }

                RecreateAxHost();
                _axHost.CreateControl();
            }

            try
            {
                ConfigureAndConnect(width, height, credential);
            }
            catch (COMException ex)
            {
                DiagnosticLog?.Invoke($"RDP COM 调用异常 ({ex.Message})，正在重建控件并重试连接...");
                RecreateAxHost();
                _axHost.CreateControl();
                ConfigureAndConnect(width, height, credential);
            }

            return false;
        }

        private void ConfigureAndConnect(int width, int height, RdpLoopbackCredential? credential)
        {
            _axHost.AttachEvents(_eventSink);

            dynamic rdp = _axHost.Ocx;

            EnsureLocalhostRdpCertificateTrusted();

            // Enable Child Session loopback mode via official IMsRdpExtendedSettings interface.
            if (rdp is IMsRdpExtendedSettings extended)
            {
                object enableChild = true;
                extended.set_Property("ConnectToChildSession", ref enableChild);
                DiagnosticLog?.Invoke("已设置 ConnectToChildSession = true。");
            }
            else
            {
                DiagnosticLog?.Invoke("警告: RDP 控件未实现 IMsRdpExtendedSettings。");
            }

            rdp.Server = "localhost";
            rdp.DesktopWidth = width;
            rdp.DesktopHeight = height;
            rdp.ColorDepth = 32;

            // Apply credentials from Credential Manager or the native prompt. The password may be
            // blank: EnsureLoopbackCredentialAsync only lets one through when Windows allows
            // blank-password remote logons.
            _activeCredential = null;
            if (credential is not null && !string.IsNullOrWhiteSpace(credential.UserName) && credential.Password is not null)
            {
                if (TryApplyLoopbackCredential(rdp, credential.UserName, credential.Password, credential.LoadedFromTarget))
                {
                    _activeCredential = credential;
                }
            }
            else
            {
                TryApplySavedLoopbackCredentials(rdp);
            }

            try
            {
                dynamic adv = rdp.AdvancedSettings9;
                adv.EnableCredSspSupport = true;
                adv.AuthenticationLevel = 0u;
                adv.SmartSizing = true;
                adv.RedirectDrives = false;
                adv.RedirectPrinters = false;
                adv.AudioRedirectionMode = 2; // Do not play audio
            }
            catch (Exception ex)
            {
                DiagnosticLog?.Invoke($"配置 AdvancedSettings9 失败: {ex.Message}");
                // Fallback to AdvancedSettings7/2 if older mstscax version.
                try
                {
                    dynamic adv2 = rdp.AdvancedSettings2;
                    adv2.SmartSizing = true;
                }
                catch { }
            }

            TryEnableCredentialSaving(rdp);

            rdp.Connect();
        }

        /// <summary>
        /// Enables IMsRdpClientNonScriptable4::AllowCredentialSaving so the Windows Security
        /// credential prompt displays and honors "Remember me", saving TERMSRV/localhost to
        /// Windows Credential Manager for subsequent unattended Child Session logins.
        /// </summary>
        private unsafe void TryEnableCredentialSaving(object ocx)
        {
            var iidNonScriptable4 = new Guid("f50fa8aa-1c7d-4f59-b15c-a90cacae1fcb");
            IntPtr pUnk = IntPtr.Zero;
            IntPtr pNonScriptable4 = IntPtr.Zero;
            try
            {
                pUnk = Marshal.GetIUnknownForObject(ocx);
                int qiHr = Marshal.QueryInterface(pUnk, in iidNonScriptable4, out pNonScriptable4);
                if (qiHr != 0 || pNonScriptable4 == IntPtr.Zero)
                {
                    DiagnosticLog?.Invoke($"RDP 控件不支持 IMsRdpClientNonScriptable4 (0x{qiHr:X8})，无法启用凭据保存。");
                    return;
                }

                // IMsRdpClientNonScriptable4 vtable slot 45 = put_AllowCredentialSaving(VARIANT_BOOL).
                const int putAllowCredentialSavingSlot = 45;
                IntPtr vtable = Marshal.ReadIntPtr(pNonScriptable4);
                IntPtr fnPtr = Marshal.ReadIntPtr(vtable, putAllowCredentialSavingSlot * IntPtr.Size);
                var putAllowCredentialSaving = (delegate* unmanaged[Stdcall]<IntPtr, short, int>)fnPtr;
                int hr = putAllowCredentialSaving(pNonScriptable4, -1); // VARIANT_TRUE
                if (hr == 0)
                {
                    DiagnosticLog?.Invoke("已启用 AllowCredentialSaving（允许保存 RDP 凭据）。");
                }
                else
                {
                    DiagnosticLog?.Invoke($"设置 AllowCredentialSaving 失败 (0x{hr:X8})。");
                }
            }
            catch (Exception ex)
            {
                DiagnosticLog?.Invoke($"启用 AllowCredentialSaving 异常（忽略）: {ex.Message}");
            }
            finally
            {
                if (pNonScriptable4 != IntPtr.Zero)
                    Marshal.Release(pNonScriptable4);
                if (pUnk != IntPtr.Zero)
                    Marshal.Release(pUnk);
            }
        }

        /// <summary>
        /// Reads saved local RDP credentials from Windows Credential Manager (if present) so
        /// accounts signed in with Windows Hello / PIN can connect to the Child Session unattended.
        /// </summary>
        private bool TryApplySavedLoopbackCredentials(dynamic rdp)
        {
            if (!TryReadSavedLoopbackCredential(out var userName, out var password, out var target))
                return false;

            if (TryApplyLoopbackCredential(rdp, userName, password, target))
            {
                _activeCredential = new RdpLoopbackCredential(userName, password, SaveOnSuccess: false, LoadedFromTarget: target);
                return true;
            }

            return false;
        }

        private bool TryApplyLoopbackCredential(dynamic rdp, string userName, string password, string? sourceTarget)
        {
            try
            {
                var sep = userName.IndexOf('\\');
                if (sep > 0 && sep < userName.Length - 1)
                {
                    rdp.Domain = userName[..sep];
                    rdp.UserName = userName[(sep + 1)..];
                }
                else
                {
                    rdp.UserName = userName;
                }

                dynamic adv2 = rdp.AdvancedSettings2;
                adv2.ClearTextPassword = password;
                var msg = !string.IsNullOrWhiteSpace(sourceTarget)
                    ? $"已从 Windows 凭据管理器加载本地子会话凭据（{sourceTarget}）。"
                    : "已应用当前账户的子会话登录凭据。";
                DiagnosticLog?.Invoke(msg);
                return true;
            }
            catch (Exception ex)
            {
                DiagnosticLog?.Invoke($"应用登录凭据失败（忽略）: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Pre-trusts this machine's own Remote Desktop TLS certificate for loopback "localhost"
        /// so CredSSP does not block unattended Child Session startup with a hidden cert warning.
        /// </summary>
        private void EnsureLocalhostRdpCertificateTrusted()
        {
            try
            {
                using var store = new X509Store("Remote Desktop", StoreLocation.LocalMachine);
                store.Open(OpenFlags.ReadOnly);
                var cert = store.Certificates
                    .Cast<X509Certificate2>()
                    .OrderByDescending(c => c.NotAfter)
                    .FirstOrDefault();
                if (cert is null) return;

                var hash = cert.GetCertHash(HashAlgorithmName.SHA256);
                using var key = Registry.CurrentUser.CreateSubKey(
                    @"Software\Microsoft\Terminal Server Client\Servers\localhost");
                if (key is null) return;

                if (key.GetValue("CertHash") is byte[] existing && existing.SequenceEqual(hash))
                    return;

                key.SetValue("CertHash", hash, RegistryValueKind.Binary);
                DiagnosticLog?.Invoke("已为本机回环 RDP 信任本地远程桌面证书。");
            }
            catch (Exception ex)
            {
                DiagnosticLog?.Invoke($"预信任本地 RDP 证书失败（忽略）: {ex.Message}");
            }
        }

        public void DisconnectChildSession()
        {
            var connectedState = TryGetConnectedState();
            var needsReset = false;
            try
            {
                dynamic rdp = _axHost.Ocx;
                if (connectedState != 0)
                {
                    rdp.Disconnect();
                }

                // If the control was mid-handshake (e.g. timed out on an auth prompt),
                // Disconnect() may not cancel the pending connection; recreate the ActiveX
                // control so it cannot finish connecting later in the background.
                if (connectedState == 2)
                {
                    needsReset = true;
                }
            }
            catch
            {
                // Recreate the ActiveX control if Disconnect() threw on a bad COM state.
                needsReset = true;
            }

            if (needsReset)
            {
                RecreateAxHost();
            }

            SetPreviewVisible(false);
        }

        public void SetPreviewVisible(bool visible)
        {
            if (visible)
            {
                ShowInTaskbar = true;
                WindowState = FormWindowState.Normal;
                Size = _lastVisibleSize;
                Location = _lastVisibleLocation;
                Opacity = 1.0;
                Show();
                Activate();
            }
            else
            {
                if (Opacity > 0.5 && Location.X > -10000)
                {
                    _lastVisibleLocation = Location;
                    _lastVisibleSize = Size;
                }

                // Keep the window shown off-screen with Opacity=0 rather than minimized
                // so Windows does not suspend Child Session desktop rendering.
                Opacity = 0.0;
                ShowInTaskbar = false;
                WindowState = FormWindowState.Normal;
                Location = new System.Drawing.Point(-32000, -32000);
            }
        }

        public void ForceCloseAndExit()
        {
            _allowClose = true;
            DisconnectChildSession();
            Close();
            Application.ExitThread();
        }
    }
}

/// <summary>
/// The account has no password and Windows' LimitBlankPasswordUse policy refuses blank-password
/// remote logons, so the loopback Child Session sign-in cannot succeed.
/// </summary>
public sealed class BlankPasswordBlockedException()
    : InvalidOperationException(Loc.Get("Child_BlankPasswordBlocked"));
