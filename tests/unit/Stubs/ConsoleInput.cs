// Test-only stub for ConsoleInput (used by Scheduler.WaitFor).
namespace Osb.Kernel.Shell
{
    internal static class ConsoleInput
    {
        public static bool CtrlCPending { get; set; }
        public static void ConsumeCtrlCPending() { CtrlCPending = false; }
    }
}
