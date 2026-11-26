using System.Threading;

namespace AudioBridge;

static class Program
{
    /// <summary>Signalled by a second launch to make the running copy show its window.</summary>
    internal static EventWaitHandle ShowSignal = null!;

    [STAThread]
    static void Main(string[] args)
    {
        bool afterUpdate = args.Contains(Updater.UpdatedFlag);

        // A copy started by an update waits (up to 15 s) for the old copy to finish closing.
        var deadline = DateTime.UtcNow.AddSeconds(afterUpdate ? 15 : 0);
        bool isFirstInstance;
        while (true)
        {
            ShowSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\AudioBridge.ShowWindow", out isFirstInstance);
            if (isFirstInstance || DateTime.UtcNow >= deadline) break;
            ShowSignal.Dispose();
            Thread.Sleep(250);
        }

        if (!isFirstInstance)
        {
            // Already running (probably in the tray): bring that window up instead of starting twice.
            ShowSignal.Set();
            return;
        }

        Updater.CleanUpOldVersion();
        ApplicationConfiguration.Initialize();
        Application.Run(new Form1());
    }
}
