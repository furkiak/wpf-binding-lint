using System.Windows;
using System.Windows.Controls;

namespace BrokenApp;

public partial class TotalView : UserControl
{
    private static readonly DependencyProperty NoteProperty = DependencyProperty.Register("Note", typeof(string), typeof(TotalView), new PropertyMetadata("VAT included"));
    private static readonly DependencyProperty HintProperty = DependencyProperty.Register(nameof(Hint), typeof(string), typeof(TotalView));

    internal string Hint => (string)GetValue(HintProperty);

    public TotalView() => InitializeComponent();
}
