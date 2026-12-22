using System.Threading.Tasks;
using Avalonia.Controls;

namespace AvaloniaSpi.Views;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog()
    {
        InitializeComponent();
        CancelBtn.Click += (_, _) => Close(false);
        ConfirmBtn.Click += (_, _) => Close(true);
    }

    public static async Task<bool> ShowAsync(
        Window owner,
        string title,
        string message,
        string confirmButtonText = "确认",
        bool isDanger = false)
    {
        var dlg = new ConfirmDialog
        {
            Title = title
        };
        dlg.HeaderText.Text = title;
        dlg.MessageText.Text = message;
        dlg.ConfirmBtn.Content = confirmButtonText;
        dlg.ConfirmBtn.Classes.Add(isDanger ? "confirm-danger" : "confirm-primary");

        var result = await dlg.ShowDialog<bool?>(owner);
        return result == true;
    }

    /// <summary>
    /// 弹出单按钮安全警告对话框（用于控制设置时序安全校验未通过告警）。
    /// </summary>
    public static async Task ShowWarningAsync(
        Window owner,
        string title,
        string message,
        string acknowledgeText = "我知道了（去修改设置）")
    {
        var dlg = new ConfirmDialog
        {
            Title = title
        };
        dlg.HeaderText.Text = title;
        dlg.MessageText.Text = message;
        dlg.CancelBtn.IsVisible = false;
        dlg.ConfirmBtn.Content = acknowledgeText;
        dlg.ConfirmBtn.Classes.Add("confirm-danger");

        await dlg.ShowDialog<bool?>(owner);
    }
}
