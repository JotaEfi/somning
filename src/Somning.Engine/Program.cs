using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Somning.Engine;
using Somning.Engine.Protocol;
using Whisper.net.LibraryLoader;
using Whisper.net.Logger;

// Suppress Windows critical-error / crash popups and exit quietly on Windows logoff/shutdown.
_ = NativeShutdown.SetErrorMode(NativeShutdown.SemFailCriticalErrors | NativeShutdown.SemNoGpFaultErrorBox);
NativeShutdown.ConsoleCtrlHandler? ctrlHandler = ctrlType =>
{
    if (ctrlType is NativeShutdown.CtrlLogoffEvent or NativeShutdown.CtrlShutdownEvent)
    {
        Environment.Exit(0);
        return true;
    }
    return false;
};
_ = NativeShutdown.SetConsoleCtrlHandler(ctrlHandler, true);

Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
var outputLock = new object();
void Write(EngineMessage message) { lock (outputLock) { Console.WriteLine(JsonLines.Serialize(message)); Console.Out.Flush(); } }
EngineOptions options;
try { options = EngineOptions.Parse(args); }
catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
{ Write(new ErrorMessage(null, ErrorCodes.BadRequest, "Invalid command line.")); return 2; }
if (!File.Exists(options.Model) || !File.Exists(options.Vad))
{ Write(new ErrorMessage(null, ErrorCodes.ModelMissing, "Required model missing.")); return 3; }
RuntimeOptions.RuntimeLibraryOrder = options.Backend == "vulkan" ? [RuntimeLibrary.Vulkan] : [RuntimeLibrary.Cpu];
var observer = new GpuLogObserver();
using var logger = LogProvider.AddLogger((level, message) =>
{
    observer.Observe(message);
    // Native diagnostic lines are operational only; decoding results are never enabled.
    if (message is not null) Console.Error.Write(message);
});
WhisperHost? host = null;
try { host = new WhisperHost(options); await host.WarmAsync(); }
catch (Exception)
{
    host?.Dispose();
    Write(new ErrorMessage(null, ErrorCodes.BackendInitFailed, "Backend initialization failed."));
    return 4;
}
using (host)
using (var executor = new InferenceExecutor(host, options, observer, Write))
{
#if SOMNING_TEST_HARNESS
    await FaultInjection.DelayReadyAsync();
#endif
    Write(new ReadyMessage(options.Backend, Path.GetFileName(options.Model), host.LoadMs, host.WarmMs,
        observer.GpuInUse, options.FlashAttention));
    var control = new ControlReader(options, executor, Write);
    var reader = new Thread(control.Run) { IsBackground = true, Name = "engine-control" };
    reader.Start();
    await executor.RunAsync();
}
GC.KeepAlive(ctrlHandler);
return 0;

internal static class NativeShutdown
{
    public const uint SemFailCriticalErrors = 0x0001;
    public const uint SemNoGpFaultErrorBox = 0x0002;
    public const uint CtrlLogoffEvent = 5;
    public const uint CtrlShutdownEvent = 6;

    [DllImport("kernel32.dll")]
    public static extern uint SetErrorMode(uint uMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandler handler, bool add);

    public delegate bool ConsoleCtrlHandler(uint ctrlType);
}
