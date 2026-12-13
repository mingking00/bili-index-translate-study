using System.Windows;

namespace BiliIndexTranslate.UiTestTarget;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        if (System.Environment.GetEnvironmentVariable("BIT_TEST_SOURCE_TEXT") is { } text)
            SourceText.Text = text;
    }
}
