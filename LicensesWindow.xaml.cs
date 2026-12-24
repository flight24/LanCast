using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace LanCast;

public partial class LicensesWindow : Window
{
    private static readonly (string Title, string Resource)[] Documents =
    [
        ("第三方组件通知", "LanCast.Licenses.ThirdPartyNotices.txt"),
        ("FFmpeg LGPL", "LanCast.Licenses.FFmpeg-LGPL.txt"),
        ("OpenH264 BSD 2-Clause", "LanCast.Licenses.OpenH264.txt"),
        ("NAudio MIT", "LanCast.Licenses.NAudio.txt"),
        ("GPLv3 许可证文本", "LanCast.Licenses.GPLv3.txt")
    ];

    public LicensesWindow()
    {
        InitializeComponent();
        foreach (var document in Documents)
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(document.Resource)
                ?? throw new InvalidDataException($"找不到内置许可证资源：{document.Resource}");
            using var reader = new StreamReader(stream);
            LicenseTabs.Items.Add(new TabItem
            {
                Header = document.Title,
                Content = new System.Windows.Controls.TextBox
                {
                    Text = reader.ReadToEnd(),
                    IsReadOnly = true,
                    TextWrapping = TextWrapping.NoWrap,
                    AcceptsReturn = true,
                    AcceptsTab = true,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Background = System.Windows.Media.Brushes.Transparent,
                    Foreground = System.Windows.Media.Brushes.Gainsboro,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(14),
                    FontFamily = new System.Windows.Media.FontFamily("Consolas, Cascadia Mono, Microsoft YaHei UI"),
                    FontSize = 11
                }
            });
        }

        LicenseTabs.SelectedIndex = 0;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
