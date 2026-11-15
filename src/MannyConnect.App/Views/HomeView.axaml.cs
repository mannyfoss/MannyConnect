using Avalonia.Controls;
using Avalonia.Input;

namespace MannyConnect.App.Views;

/// <summary>The "Connections" tab: details of the selected connection, sessions and log.</summary>
public partial class HomeView : UserControl
{
    public HomeView()
    {
        InitializeComponent();
        NameBox.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Escape) NameEditFinished?.Invoke();
        };
    }

    /// <summary>Raised when the user presses Enter/Escape in the name box.</summary>
    public event Action? NameEditFinished;

    public void FocusName()
    {
        NameBox.Focus();
        NameBox.SelectAll();
    }
}
