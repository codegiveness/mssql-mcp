/// <summary>
/// Loaded into the real server through DOTNET_STARTUP_HOOKS, which requires this exact type
/// name without a namespace. Writes to the console once the trigger file exists, the way a
/// library inside the server would.
/// </summary>
internal static class StartupHook
{
    internal const string TriggerVariable = "TEST_STRAY_CONSOLE_TRIGGER";
    internal const string DoneSuffix = ".done";
    internal const string StrayText = "stray console text";

    public static void Initialize()
    {
        string trigger = Environment.GetEnvironmentVariable(TriggerVariable)!;
        Thread writer = new(() =>
        {
            while (!File.Exists(trigger))
            {
                Thread.Sleep(20);
            }
            Console.WriteLine(StrayText);
            File.WriteAllText(trigger + DoneSuffix, "");
        })
        {
            IsBackground = true,
        };
        writer.Start();
    }
}
