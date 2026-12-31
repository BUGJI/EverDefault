using System.Reflection;
using System.Windows.Controls;

namespace EverDefault.App
{
    public partial class AboutPage : UserControl, IAppPage
    {
        private static readonly string ClientVersion = "界面版本 " + AppVersion();

        public AboutPage()
        {
            InitializeComponent();
            VersionText.Text = ClientVersion;
        }

        public void ApplySnapshot(RefreshSnapshot snapshot)
        {
            var status = snapshot.Status;
            var text = ClientVersion;
            if (snapshot.ServiceRunning && status != null)
            {
                if (!string.IsNullOrWhiteSpace(status.Version))
                    text += "   |   服务版本 " + status.Version;
                if (!string.IsNullOrWhiteSpace(status.OsDescription))
                    text += "   |   " + status.OsDescription;
            }
            if (VersionText.Text != text) VersionText.Text = text;
        }

        private static string AppVersion()
        {
            var assembly = Assembly.GetExecutingAssembly();
            var version = assembly.GetName().Version;
            return version == null ? "未知" : version.ToString();
        }
    }
}
