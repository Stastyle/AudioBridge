using System.Threading;

namespace AudioBridge;

static class Program
{
    /// <summary>Signalled by a second launch to make the running copy show its window.</summary>
    internal static EventWaitHandle ShowSignal = null!;

    [STAThread]
    static void Main()
    {
        ShowSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\AudioBridge.ShowWindow", out bool isFirstInstance);
        if (!isFirstInstance)
        {
            // Already running (probably in the tray): bring that window up instead of starting twice.
            ShowSignal.Set();
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new Form1());
    }
}
