using System.Windows;
using System.Windows.Controls;
using EverDefault.App;
using EverDefault.Core.Model;

namespace EverDefault.DesktopSmoke
{
    internal static partial class Program
    {
        private static void TestEditorDraft()
        {
            var form = new RuleEditorPanel();
            form.Configure(RuleModule.DefaultApp);
            form.CanSave = true;
            form.BeginNew();
            var files = (TextBox)form.FindName("ExtensionsBox");
            var shared = (TextBox)form.FindName("ProgIdBox");
            var warning = (TextBlock)form.FindName("ValidationText");
            var details = (Expander)form.FindName("ProgIdAdvanced");
            Check(!form.CanSave && !form.IsDirty && warning.Visibility == Visibility.Collapsed,
                "empty new drafts start quietly with Save disabled");
            form.LoadRule(new DefaultAppRule
            {
                Extensions = { ".a", ".b" }, Protocols = null,
                ProgIdMap = { { ".a", "Example.A" }, { ".b", "Example.B" } }
            });
            Check(form.CanSave && !form.IsDirty, "legacy null protocol list loads without dropping file mappings");
            files.Text = ".a";
            var saved = form.BuildRule(out var error);
            Check(error == null && saved != null, "remove a mapped extension");
            form.AcceptSaved(saved);
            files.Text = ".a; .b";
            Check(form.IsDirty && !form.CanSave && details.IsExpanded &&
                warning.Text.Contains(".b") && form.BuildRule(out error) == null && error == warning.Text,
                "re-adding a removed extension requires an explicit handler");
            shared.Text = "Example.Shared";
            Check(form.CanSave && warning.Visibility == Visibility.Collapsed,
                "shared fallback fixes the draft in place");
            form.ShowError("simulated save rejection");
            form.CanSave = false;
            form.CanSave = true;
            Check(warning.Text == "simulated save rejection" && warning.Visibility == Visibility.Visible,
                "connection updates preserve the server warning");
            form.LoadRule(new DefaultAppRule { Extensions = null, Protocols = null, ProgIdMap = null });
            Check(!form.CanSave && warning.Visibility == Visibility.Visible,
                "invalid saved targets can be corrected without a crash");
        }
    }
}
