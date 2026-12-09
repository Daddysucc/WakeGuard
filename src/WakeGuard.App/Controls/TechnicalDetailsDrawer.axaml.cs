using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;

namespace WakeGuard.App.Controls;

public partial class TechnicalDetailsDrawer : UserControl
{
    public static readonly StyledProperty<string> TitleProperty =
        AvaloniaProperty.Register<TechnicalDetailsDrawer, string>(nameof(Title), "Technical Details");

    public static readonly StyledProperty<string> DetailsTextProperty =
        AvaloniaProperty.Register<TechnicalDetailsDrawer, string>(nameof(DetailsText), string.Empty);

    public static readonly StyledProperty<string> EmptyMessageProperty =
        AvaloniaProperty.Register<TechnicalDetailsDrawer, string>(
            nameof(EmptyMessage),
            "Select an item to inspect technical details.");

    public static readonly StyledProperty<bool> HasSelectionProperty =
        AvaloniaProperty.Register<TechnicalDetailsDrawer, bool>(nameof(HasSelection), true);

    public static readonly StyledProperty<ICommand?> CopyCommandProperty =
        AvaloniaProperty.Register<TechnicalDetailsDrawer, ICommand?>(nameof(CopyCommand));

    public static readonly StyledProperty<ICommand?> CloseCommandProperty =
        AvaloniaProperty.Register<TechnicalDetailsDrawer, ICommand?>(nameof(CloseCommand));

    public TechnicalDetailsDrawer()
    {
        InitializeComponent();
    }

    public string Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string DetailsText
    {
        get => GetValue(DetailsTextProperty);
        set => SetValue(DetailsTextProperty, value);
    }

    public string EmptyMessage
    {
        get => GetValue(EmptyMessageProperty);
        set => SetValue(EmptyMessageProperty, value);
    }

    public bool HasSelection
    {
        get => GetValue(HasSelectionProperty);
        set => SetValue(HasSelectionProperty, value);
    }

    public ICommand? CopyCommand
    {
        get => GetValue(CopyCommandProperty);
        set => SetValue(CopyCommandProperty, value);
    }

    public ICommand? CloseCommand
    {
        get => GetValue(CloseCommandProperty);
        set => SetValue(CloseCommandProperty, value);
    }
}
