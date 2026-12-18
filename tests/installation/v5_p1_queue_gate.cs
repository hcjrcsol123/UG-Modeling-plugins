using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using NXOpen;

public static class P1QueueGate
{
    public static void Main(string[] args)
    {
        Session session = Session.GetSession();
        Part part = session.Parts.Work;
        if (session.IsBatch || part == null) throw new InvalidOperationException("Interactive work part required");
        string folder = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(part.FullPath), "..", "evidence"));
        string request = Path.Combine(folder, "p1-gate.request");
        string started = Path.Combine(folder, "p1-gate.started");
        string release = Path.Combine(folder, "p1-gate.release");
        string done = Path.Combine(folder, "p1-gate.done");
        if (!File.Exists(request) || File.Exists(started) || File.Exists(release) || File.Exists(done))
            throw new InvalidOperationException("Expected a fresh acceptance gate request");
        using (StreamWriter marker = new StreamWriter(new FileStream(started, FileMode.CreateNew)))
        {
            marker.WriteLine("pid=" + Process.GetCurrentProcess().Id);
            marker.WriteLine("managed_thread=" + Thread.CurrentThread.ManagedThreadId + "; apartment=" + Thread.CurrentThread.GetApartmentState());
            marker.WriteLine("part=" + part.FullPath);
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                string name = assembly.GetName().Name;
                if (name == "M2Entry" || name == "M2Startup" || name == "M2Bridge")
                    marker.WriteLine(name + "=" + assembly.Location);
            }
        }
        Stopwatch elapsed = Stopwatch.StartNew();
        while (!File.Exists(release) && elapsed.Elapsed < TimeSpan.FromSeconds(40)) Thread.Sleep(20);
        File.WriteAllText(done, File.Exists(release) ? "released" : "timed out");
    }

    public static int GetUnloadOption(string arg) { return (int)Session.LibraryUnloadOption.Immediately; }
}
