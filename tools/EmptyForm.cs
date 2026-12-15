using System;
using System.Windows.Forms;

/// <summary>对照实验：最小 WinForms 程序，用来判断内存/虚拟大小是不是框架固有。</summary>
internal static class EmptyForm
{
    [STAThread]
    private static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Form f = new Form();
        f.Text = "EmptyFormProbe";
        f.Width = 300;
        f.Height = 200;
        Application.Run(f);
    }
}
