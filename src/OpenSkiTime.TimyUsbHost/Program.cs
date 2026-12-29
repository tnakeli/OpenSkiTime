using System;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace OpenSkiTime.TimyUsbHost;

// No race rules, database access or credentials. Unchanged SDK byte/text fields go over stdout.
// The optional vendor library is loaded at runtime; no vendor binaries are distributed in the repository.
// ALGE's library opens every connected Timy, so a second host process would find none: the application runs one host for
// all its Timy USB connections. Every event carries its Timy's Windows instance ID; each capture source picks its own Timy.
// An N line gives the serial number a connected Timy reports when asked, or nothing when it does not answer; for a named
// Timy an I line follows with the number printed under it and its program version (tab-separated, empty when not known).
// Input lines: "FLUSH <token>" is answered with an F line once the events received before it are written; any other line
// or the end of input stops the host.
internal static class Program
{
    private static volatile bool s_stopped;
    private static readonly object s_output = new object();
    // ALGE's current library replaces the former mixed-mode x64 library; both have the same API.
    private static readonly string[] s_libraries = { "AlgeTimyUsb.dll", "AlgeTimyUsb.x64.dll" };

    [STAThread]
    private static int Main(string[] args)
    {
        Diagnostics.FailureReports.Install("Timy USB");
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        try
        {
            if (args.Length < 1) { throw new ArgumentException("SDK directory required."); }
            var folder = Path.GetFullPath(args[0]);
            Environment.SetEnvironmentVariable("PATH", folder + ";" + Environment.GetEnvironmentVariable("PATH"));
            var library = s_libraries.Select(x => Path.Combine(folder, x)).FirstOrDefault(File.Exists)
                ?? throw new FileNotFoundException("ALGE USB library not found.");
            var assembly = Assembly.LoadFrom(library);
            var type = assembly.GetType("Alge.TimyUsb", throwOnError: true)!;
            using (var control = new Control())
            {
                _ = control.Handle;
                // The SDK raises its events through this control's message queue. A flush answer is posted to the same
                // queue, so it follows every event the SDK queued before the request, also one not yet dispatched.
                var reader = new Thread(() =>
                {
                    string line;
                    while ((line = Console.ReadLine()) != null && line.StartsWith("FLUSH ", StringComparison.Ordinal))
                    {
                        var token = line.Substring(6).Trim();
                        try { control.BeginInvoke(new Action(() => Emit("F", "", token))); }
                        catch (InvalidOperationException) { break; }
                    }
                    s_stopped = true;
                }) { IsBackground = true };
                reader.Start();
                var usb = Activator.CreateInstance(type, control)!;
                // The SDK's events and the loop below run on this one thread. Sending only queues the question in the SDK,
                // which writes on a thread of its own: a Timy that does not take it keeps being received.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var identification = new TimyIdentification(TimySdkEvent.Send, (id, serial) => Emit("N", id, serial),
                    (id, number, firmware) => Emit("I", id, number + "\t" + firmware));
                Subscribe(type, usb, "BytesReceived", (_, e) =>
                {
                    var id = TimySdkEvent.DeviceId(e);
                    Emit("T", id, Stamp() + "\t" + Convert.ToBase64String(TimySdkEvent.Capture(e)));
                    identification.Received(id, TimySdkEvent.Text(e), clock.ElapsedMilliseconds);
                });
                Subscribe(type, usb, "DeviceConnected", (_, e) =>
                {
                    var id = TimySdkEvent.DeviceId(e);
                    Emit("C", id, Stamp() + "\tConnected");
                    identification.Connected(id, TimySdkEvent.Device(e), clock.ElapsedMilliseconds);
                });
                Subscribe(type, usb, "DeviceDisconnected", (_, e) =>
                {
                    var id = TimySdkEvent.DeviceId(e);
                    identification.Disconnected(id);
                    Emit("D", id, Stamp() + "\tDisconnected");
                });
                Emit("S", "", "Waiting for Timy USB - check cable and installed ALGE driver");
                type.GetMethod("Start", Type.EmptyTypes)!.Invoke(usb, null);
                try
                {
                    while (!s_stopped) { Application.DoEvents(); identification.Tick(clock.ElapsedMilliseconds); Thread.Sleep(5); }
                    Application.DoEvents(); // events and flush answers already queued
                }
                finally { type.GetMethod("Stop", Type.EmptyTypes)!.Invoke(usb, null); }
            }
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var reason = ex is TargetInvocationException invocation && invocation.InnerException != null ? invocation.InnerException : ex;
            Diagnostics.FailureReports.Save("Timy USB", "Host stopped", reason, "", DateTimeOffset.Now);
            Emit("E", "", "Timy USB host failed (" + reason.GetType().Name + "). Check the ALGE library, native runtimes and USB driver.");
            return 1;
        }
    }

    // When the SDK raised the event, before the line waits in the output pipe: UTC ticks for the journal, and the
    // system-wide monotonic counter (QueryPerformanceCounter, shared by every process) for ordering against a run change.
    private static string Stamp() => DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)
        + "\t" + System.Diagnostics.Stopwatch.GetTimestamp().ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static void Subscribe(Type type, object instance, string name, Action<object, object> callback)
    {
        var info = type.GetEvent(name)!;
        var handlerType = info.EventHandlerType!;
        var parameters = handlerType.GetMethod("Invoke")!.GetParameters().Select(p => Expression.Parameter(p.ParameterType, p.Name)).ToArray();
        var invoke = Expression.Invoke(Expression.Constant(callback), parameters.Select(p => Expression.Convert(p, typeof(object))));
        info.AddEventHandler(instance, Expression.Lambda(handlerType, invoke, parameters).Compile());
    }

    private static void Emit(string kind, string id, string text)
    {
        lock (s_output)
        {
            Console.Out.WriteLine(kind + "\t" + id + "\t" + text.Replace("\r", " ").Replace("\n", " "));
            Console.Out.Flush();
        }
    }
}
