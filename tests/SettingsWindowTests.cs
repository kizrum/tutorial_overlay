using System;
using System.Drawing;
using System.Linq;

namespace TutorialOverlay.Tests;

public static class SettingsWindowTests
{
    /// <summary>The tray's settings window builds (every page, every control found by its tag) and closes.</summary>
    public static void TestTheSettingsWindowOpens()
    {
        Exception? err = null;
        var th = new System.Threading.Thread(() =>
        {
            try
            {
                SettingsWindow.Open("look");
                SettingsWindow.CloseForTests();
            }
            catch (Exception e) { err = e; }
        });
        th.SetApartmentState(System.Threading.ApartmentState.STA);
        th.Start();
        th.Join(20000);
        A.Check(err == null, "the settings window opens: " + err);
    }
}
