using System.Windows;

namespace AetherLocalAiSetup;

public partial class App : Application
{
    internal bool HardwareAssessmentMode { get; set; }
    internal bool HardwareAssessmentCompleted { get; set; }

    protected override void OnExit(ExitEventArgs e)
    {
        if (HardwareAssessmentMode && !HardwareAssessmentCompleted)
            e.ApplicationExitCode = 1;
        base.OnExit(e);
    }
}
