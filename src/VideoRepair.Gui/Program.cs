namespace VideoRepair.Gui;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var smoke = args.Contains("--smoke");
        ApplicationConfiguration.Initialize();
        // Hidden test modes, see MainForm.Automation.cs.
        if (args is ["--e2e" or "--e2e-stop", ..]) return MainForm.RunAutomation(args);
        // In smoke mode an exception must fail the process instead of opening a dialog.
        if (smoke) Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        if (smoke && !SelfCheck()) return 2;

        using var form = new MainForm();
        if (smoke)
        {
            var timer = new System.Windows.Forms.Timer { Interval = 500 };
            timer.Tick += (_, _) => { timer.Dispose(); form.Close(); };
            form.Shown += (_, _) => { form.ShowAllPagesOnce(); timer.Start(); };
        }
        Application.Run(form);
        return 0;
    }

    private static bool SelfCheck()
    {
        var s = new JobSettings(@"C:\ref.mp4", @"C:\out\", 0, 100, "Auto", "canon_dat_repair",
            " -af twos -pcm -pcmcut 0 ", true, false, "AVI", false);
        var args = RepairJob.BuildArgs(s, @"C:\in-a.mp4", 100L * 1024 * 1024 * 1024, @"C:\out\in-a.mp4");
        return string.Join('|', args) ==
            @"-atomdump|-i|C:\in-a.mp4|-o|C:\out\in-a.mp4|-entropy|65536|-start|0|-stop|100|-nfd|-ref|C:\ref.mp4|-canonrepi|-af|twos|-pcm|-pcmcut|0"
            && !RepairJob.SplitParams("  ").Any();
    }
}
