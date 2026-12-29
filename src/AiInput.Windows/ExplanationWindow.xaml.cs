using System.Windows;

namespace AiInput.Windows;

public partial class ExplanationWindow : Window
{
    public ExplanationWindow()
    {
        InitializeComponent();
    }

    public void SetText(string text)
    {
        ExplanationTextBox.Text = text;
        ExplanationTextBox.ScrollToHome();
    }
}
