using System;
using System.Threading;
using System.Windows.Forms;

namespace copilot_auto_tray
{
    static class Program
    {
        private static Mutex _mutex;

        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            #region 检查是否已有实例在运行
            bool createdNew;
            // 创建一个跨会话的全局命名的互斥体
            _mutex = new Mutex(true, "Global\\CopilotAutoTray_SingleInstance", out createdNew);
            if (!createdNew)
            {
                // 首个实例可能仍在启动服务，等它就绪再开窗口，避免打开错误页；
                // 已有窗口时只会把它聚焦到前台
                CopilotTrayApp.WaitForServerReady(20);
                CopilotTrayApp.OpenBrowser(false);
                Application.Exit();
                return;
            }
            #endregion

            Application.Run(new CopilotTrayApp());
        }
    }
}