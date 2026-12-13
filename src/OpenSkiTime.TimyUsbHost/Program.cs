using System;
using System.Collections.Concurrent;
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
        try
        {
            if (args.Length < 1) { throw new ArgumentException("SDK directory required."); }
            var folder = Path.GetFullPath(args[0]);
            Environment.SetEnvironmentVariable("PATH", folder + ";" + Environment.GetEnvironmentVariable("PATH"));
            var library = s_libraries.Select(x => Path.Combine(folder, x)).FirstOrDefault(File.Exists)
                ?? throw new FileNotFoundException("ALGE USB library not found.");
            var assembly = Assembly.LoadFrom(library);
            var type = assembly.GetType("Alge.TimyUsb", throwOnError: true)!;
            var flushes = new ConcurrentQueue<string>();
            var reader = new Thread(() =>
            {
                string line;
                while ((line = Console.ReadLine()) != null && line.StartsWith("FLUSH ", StringComparison.Ordinal)) { flushes.Enqueue(line.Substring(6).Trim()); }
                s_stopped = true;
            }) { IsBackground = true };
            reader.Start();
            using (var control = new Control())
            {
                _ = control.Handle;
                var usb = Activator.CreateInstance(type, control)!;
                Subscribe(type, usb, "BytesReceived", (_, e) =>
                {
                    Emit("T", TimySdkEvent.DeviceId(e), Convert.ToBase64String(TimySdkEvent.Capture(e)));
                });
                Subscribe(type, usb, "DeviceConnected", (_, e) =>
                {
                    Emit("C", TimySdkEvent.DeviceId(e), "Connected");
                });
                Subscribe(type, usb, "DeviceDisconnected", (_, e) =>
                {
                    Emit("D", TimySdkEvent.DeviceId(e), "Disconnected");
                });
                Emit("S", "", "Waiting for Timy USB - check cable and installed ALGE driver");
                type.GetMethod("Start", Type.EmptyTypes)!.Invoke(usb, null);
                try
                {
                    // SDK events are raised on this thread inside DoEvents, so a flush answered after it follows them.
                    while (!s_stopped) { Application.DoEvents(); AnswerFlushes(flushes); Thread.Sleep(5); }
                    Application.DoEvents();
                    AnswerFlushes(flushes);
                }
                finally { type.GetMethod("Stop", Type.EmptyTypes)!.Invoke(usb, null); }
            }
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var reason = ex is TargetInvocationException invocation && invocation.InnerException != null ? invocation.InnerException : ex;
            Emit("E", "", "Timy USB host failed (" + reason.GetType().Name + "). Check the ALGE library, native runtimes and USB driver.");
            return 1;
        }
    }

    private static void AnswerFlushes(ConcurrentQueue<string> flushes)
    {
        while (flushes.TryDequeue(out var token)) { Emit("F", "", token); }
    }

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
