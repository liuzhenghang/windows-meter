using System;
using System.Drawing;
using System.Windows.Forms;

/// <summary>
/// 测试用"假全屏窗口"：无边框、铺满主显示器、抢到前台。
/// 用来验证贴条的全屏隐藏逻辑，不参与正式功能。
/// </summary>
internal static class FullScreenProbe
{
    [STAThread]
    private static void Main()
    {
        Application.EnableVisualStyles();
        Rectangle b = Screen.PrimaryScreen.Bounds;

        Form f = new Form();
        f.FormBorderStyle = FormBorderStyle.None;
        f.StartPosition = FormStartPosition.Manual;
        f.Bounds = b;
        f.BackColor = Color.DarkSlateGray;
        f.TopMost = false;
        f.ShowInTaskbar = false;
        f.Text = "FullScreenProbe";
        f.Shown += delegate
        {
            f.Activate();
            f.BringToFront();
        };
        Application.Run(f);
    }
}
