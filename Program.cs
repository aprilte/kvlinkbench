using System;
using System.Windows.Forms;

namespace PlcReadBench
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}

namespace System.Runtime.CompilerServices
{
    /// <summary>recordを使うためにコンパイラが求める型。.NET Framework 4.8にはないため定義する</summary>
    internal static class IsExternalInit
    {
    }
}
