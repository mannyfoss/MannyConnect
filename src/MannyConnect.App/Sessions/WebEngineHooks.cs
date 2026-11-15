using System.Runtime.InteropServices;
using Avalonia.Platform;
using MannyConnect.App.ViewModels;
using MannyConnect.Core.Security;

namespace MannyConnect.App.Sessions;

/// <summary>
/// Lets each platform's web engine accept a certificate the user has explicitly trusted in MannyConnect
/// (and only that exact certificate, matched by SHA-256 fingerprint). Everything else keeps the engine's
/// normal behaviour, so an unexpected certificate still fails.
/// </summary>
internal static class WebEngineHooks
{
    private static WebCertificateTrust? _trust;
    private static Action<string, string>? _log;

    /// <summary>Hooks the engine behind a newly created web view. Returns an object to keep alive with the view.</summary>
    public static object? Attach(IPlatformHandle? handle, MainViewModel owner)
    {
        _trust = owner.WebCertificates;
        _log = owner.AddLog;
        if (handle is null) return null;
        try
        {
#if WINDOWS
            if (handle is IWindowsWebView2PlatformHandle win && win.CoreWebView2 != IntPtr.Zero)
                return WebView2Tls.Attach(win.CoreWebView2);
#endif
            if (OperatingSystem.IsLinux() && handle is IGtkWebViewPlatformHandle gtk && gtk.WebKitWebView != IntPtr.Zero)
                GtkTls.Attach(gtk.WebKitWebView);
            else if (OperatingSystem.IsMacOS() && handle is IAppleWKWebViewPlatformHandle apple && apple.WKWebView != IntPtr.Zero)
                AppleTls.Attach(apple.WKWebView);
        }
        catch (Exception ex)
        {
            owner.AddLog("Warning", $"Built-in browser: couldn't hook certificate handling ({ex.Message}). " +
                                    "Pages with self-signed certificates may need to be opened in your default browser.");
        }
        return null;
    }

    private static void Log(string level, string message)
    {
        var log = _log;
        if (log is not null) Avalonia.Threading.Dispatcher.UIThread.Post(() => log(level, message));
    }

    private static bool IsApproved(string host, int port, ReadOnlySpan<byte> der) =>
        _trust?.IsApproved(host, port, WebCertificateProbe.Fingerprint(der)) == true;

    private static (string Host, int Port)? HostPort(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? (u.Host, u.Port) : null;

#if WINDOWS
    // ------------------------------------------------------------------------------- Edge WebView2
    private static class WebView2Tls
    {
        public static object Attach(IntPtr coreWebView2)
        {
            var core = Microsoft.Web.WebView2.Core.CoreWebView2.CreateFromComICoreWebView2(coreWebView2);
            core.ServerCertificateErrorDetected += (_, e) =>
            {
                try
                {
                    if (HostPort(e.RequestUri) is not { } hp) return;
                    using var cert = e.ServerCertificate.ToX509Certificate2();
                    if (IsApproved(hp.Host, hp.Port, cert.RawData))
                        e.Action = Microsoft.Web.WebView2.Core.CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
                }
                catch (Exception) { }
            };
            return core;
        }
    }
#endif

    // ------------------------------------------------------------------------------- WebKitGTK (Linux)
    private static unsafe class GtkTls
    {
        private static bool _ready;
        private static delegate* unmanaged<IntPtr, IntPtr> _getContext;
        private static delegate* unmanaged<IntPtr, IntPtr, byte*, void> _allowCert;
        private static delegate* unmanaged<IntPtr, IntPtr, void> _loadUri;
        private static delegate* unmanaged<IntPtr, byte*, IntPtr, IntPtr, IntPtr, int, ulong> _connect;
        private static delegate* unmanaged<IntPtr, byte*, IntPtr*, IntPtr, void> _objectGet;
        private static delegate* unmanaged<IntPtr, void> _byteArrayUnref;

        [StructLayout(LayoutKind.Sequential)]
        private struct GByteArray { public byte* Data; public uint Length; }

        private static IntPtr Load(params string[] names)
        {
            foreach (var n in names)
                if (NativeLibrary.TryLoad(n, out var h)) return h;
            throw new DllNotFoundException(names[0]);
        }

        private static void Init()
        {
            if (_ready) return;
            var webkit = Load("libwebkit2gtk-4.1.so.0", "libwebkit2gtk-4.0.so.37");
            var gobject = Load("libgobject-2.0.so.0");
            var glib = Load("libglib-2.0.so.0");
            _getContext = (delegate* unmanaged<IntPtr, IntPtr>)NativeLibrary.GetExport(webkit, "webkit_web_view_get_context");
            _allowCert = (delegate* unmanaged<IntPtr, IntPtr, byte*, void>)NativeLibrary.GetExport(webkit, "webkit_web_context_allow_tls_certificate_for_host");
            _loadUri = (delegate* unmanaged<IntPtr, IntPtr, void>)NativeLibrary.GetExport(webkit, "webkit_web_view_load_uri");
            _connect = (delegate* unmanaged<IntPtr, byte*, IntPtr, IntPtr, IntPtr, int, ulong>)NativeLibrary.GetExport(gobject, "g_signal_connect_data");
            _objectGet = (delegate* unmanaged<IntPtr, byte*, IntPtr*, IntPtr, void>)NativeLibrary.GetExport(gobject, "g_object_get");
            _byteArrayUnref = (delegate* unmanaged<IntPtr, void>)NativeLibrary.GetExport(glib, "g_byte_array_unref");
            _ready = true;
        }

        public static void Attach(IntPtr webView)
        {
            Init();
            fixed (byte* signal = "load-failed-with-tls-errors\0"u8)
                _connect(webView, signal, (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, int, IntPtr, int>)&OnTlsError,
                    IntPtr.Zero, IntPtr.Zero, 0);
        }

        // gboolean (*)(WebKitWebView*, gchar* failing_uri, GTlsCertificate*, GTlsCertificateFlags, gpointer). Runs on the GTK thread.
        [UnmanagedCallersOnly]
        private static int OnTlsError(IntPtr webView, IntPtr failingUri, IntPtr certificate, int errors, IntPtr userData)
        {
            try
            {
                var url = Marshal.PtrToStringUTF8(failingUri);
                if (HostPort(url) is not { } hp || certificate == IntPtr.Zero) return 0;
                IntPtr array = IntPtr.Zero;
                fixed (byte* prop = "certificate\0"u8) _objectGet(certificate, prop, &array, IntPtr.Zero);
                if (array == IntPtr.Zero) return 0;
                bool approved;
                try
                {
                    var ba = (GByteArray*)array;
                    approved = IsApproved(hp.Host, hp.Port, new ReadOnlySpan<byte>(ba->Data, (int)ba->Length));
                }
                finally
                {
                    _byteArrayUnref(array);
                }
                if (!approved) return 0; // WebKit shows its error page

                var host = System.Text.Encoding.UTF8.GetBytes(WebCertificateTrust.NormaliseHost(hp.Host) + "\0");
                fixed (byte* h = host) _allowCert(_getContext(webView), certificate, h);
                _loadUri(webView, failingUri);
                return 1;
            }
            catch (Exception)
            {
                return 0;
            }
        }
    }

    // ------------------------------------------------------------------------------- WKWebView (macOS)
    private static unsafe class AppleTls
    {
        private const string ObjC = "/usr/lib/libobjc.A.dylib";
        private const string Security = "/System/Library/Frameworks/Security.framework/Security";
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const string Selector = "webView:didReceiveAuthenticationChallenge:completionHandler:";

        [DllImport(ObjC)] private static extern IntPtr objc_getClass(string name);
        [DllImport(ObjC)] private static extern IntPtr sel_registerName(string name);
        [DllImport(ObjC)] private static extern IntPtr object_getClass(IntPtr obj);
        [DllImport(ObjC)] private static extern IntPtr class_getSuperclass(IntPtr cls);
        [DllImport(ObjC)] private static extern IntPtr class_getInstanceMethod(IntPtr cls, IntPtr sel);
        [DllImport(ObjC)] private static extern IntPtr method_setImplementation(IntPtr method, IntPtr imp);
        [DllImport(ObjC)] [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool class_addMethod(IntPtr cls, IntPtr sel, IntPtr imp, string types);

        [DllImport(Security)] private static extern IntPtr SecTrustCopyCertificateChain(IntPtr trust);
        [DllImport(Security)] private static extern IntPtr SecCertificateCopyData(IntPtr cert);
        [DllImport(CoreFoundation)] private static extern nint CFArrayGetCount(IntPtr array);
        [DllImport(CoreFoundation)] private static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, nint index);
        [DllImport(CoreFoundation)] private static extern byte* CFDataGetBytePtr(IntPtr data);
        [DllImport(CoreFoundation)] private static extern nint CFDataGetLength(IntPtr data);
        [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr obj);

        private static readonly IntPtr MsgSend = NativeLibrary.GetExport(NativeLibrary.Load(ObjC), "objc_msgSend");
        private static readonly object Lock = new();
        // Classes we hooked, with the implementation they had before (zero if none).
        private static readonly Dictionary<IntPtr, IntPtr> Original = new();

        private static IntPtr Send(IntPtr obj, string sel) =>
            ((delegate* unmanaged<IntPtr, IntPtr, IntPtr>)MsgSend)(obj, sel_registerName(sel));

        private static string? NsString(IntPtr ns) =>
            ns == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(Send(ns, "UTF8String"));

        public static void Attach(IntPtr wkWebView)
        {
            var navDelegate = Send(wkWebView, "navigationDelegate");
            if (navDelegate == IntPtr.Zero) throw new InvalidOperationException("the web view has no navigation delegate");
            var cls = object_getClass(navDelegate);
            var sel = sel_registerName(Selector);
            var imp = (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)&OnChallenge;
            string how = "already hooked";
            lock (Lock)
            {
                var hooked = false;
                for (var c = cls; c != IntPtr.Zero; c = class_getSuperclass(c))
                    if (Original.ContainsKey(c)) { hooked = true; break; }
                if (!hooked)
                {
                    var existing = class_getInstanceMethod(cls, sel);
                    if (existing == IntPtr.Zero)
                    {
                        if (!class_addMethod(cls, sel, imp, "v@:@@@?")) throw new InvalidOperationException("couldn't add the challenge handler");
                        Original[cls] = IntPtr.Zero;
                        how = "added";
                    }
                    else
                    {
                        Original[cls] = method_setImplementation(existing, imp);
                        how = "replaced";
                    }
                }
            }

            // WebKit checks which methods the delegate has when the delegate is assigned, which happened
            // before we added ours. Assigning it again makes this web view use the handler too.
            Send(navDelegate, "retain");
            try
            {
                SendPtr(wkWebView, "setNavigationDelegate:", IntPtr.Zero);
                SendPtr(wkWebView, "setNavigationDelegate:", navDelegate);
            }
            finally
            {
                Send(navDelegate, "release");
            }
            Log("Info", $"Built-in browser: certificate handler ready ({how}).");
        }

        private static void SendPtr(IntPtr obj, string sel, IntPtr arg) =>
            ((delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)MsgSend)(obj, sel_registerName(sel), arg);

        private static IntPtr OriginalFor(IntPtr self)
        {
            lock (Lock)
                for (var c = object_getClass(self); c != IntPtr.Zero; c = class_getSuperclass(c))
                    if (Original.TryGetValue(c, out var imp)) return imp;
            return IntPtr.Zero;
        }

        // completionHandler is a block: void (^)(NSURLSessionAuthChallengeDisposition, NSURLCredential*).
        private static void Complete(IntPtr block, nint disposition, IntPtr credential)
        {
            var invoke = Marshal.ReadIntPtr(block, 16); // Block_layout: isa, flags, reserved, invoke
            ((delegate* unmanaged<IntPtr, nint, IntPtr, void>)invoke)(block, disposition, credential);
        }

        [UnmanagedCallersOnly]
        private static void OnChallenge(IntPtr self, IntPtr cmd, IntPtr webView, IntPtr challenge, IntPtr completion)
        {
            try
            {
                var space = Send(challenge, "protectionSpace");
                if (NsString(Send(space, "authenticationMethod")) == "NSURLAuthenticationMethodServerTrust")
                {
                    var host = NsString(Send(space, "host")) ?? "";
                    var port = (int)((delegate* unmanaged<IntPtr, IntPtr, nint>)MsgSend)(space, sel_registerName("port"));
                    var trust = Send(space, "serverTrust");
                    var approved = trust != IntPtr.Zero && LeafApproved(trust, host, port);
                    Log(approved ? "Info" : "Warning", approved
                        ? $"Built-in browser: accepted the trusted certificate for {host}:{port}."
                        : $"Built-in browser: {host}:{port} presented a certificate that isn't on the trusted list; leaving it to macOS.");
                    if (approved)
                    {
                        var credential = ((delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr>)MsgSend)(
                            objc_getClass("NSURLCredential"), sel_registerName("credentialForTrust:"), trust);
                        Complete(completion, 0 /* UseCredential */, credential);
                        return;
                    }
                }
            }
            catch (Exception) { }

            var original = OriginalFor(self);
            if (original != IntPtr.Zero)
                ((delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>)original)(self, cmd, webView, challenge, completion);
            else
                Complete(completion, 1 /* PerformDefaultHandling */, IntPtr.Zero);
        }

        private static bool LeafApproved(IntPtr trust, string host, int port)
        {
            var chain = SecTrustCopyCertificateChain(trust);
            if (chain == IntPtr.Zero) return false;
            try
            {
                if (CFArrayGetCount(chain) < 1) return false;
                var data = SecCertificateCopyData(CFArrayGetValueAtIndex(chain, 0));
                if (data == IntPtr.Zero) return false;
                try { return IsApproved(host, port, new ReadOnlySpan<byte>(CFDataGetBytePtr(data), (int)CFDataGetLength(data))); }
                finally { CFRelease(data); }
            }
            finally
            {
                CFRelease(chain);
            }
        }
    }
}
