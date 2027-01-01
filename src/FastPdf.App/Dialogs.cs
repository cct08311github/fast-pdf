using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace FastPdf.App;

/// <summary>Small windows for messages, questions and passwords.</summary>
internal static class Dialogs
{
    public static Task ShowAsync(Window owner, string title, string text) => Open<bool>(owner, title, text, null, ("確定", true, true));

    public static Task<bool> ConfirmAsync(Window owner, string title, string text, string yes, string no) =>
        Open(owner, title, text, null, (no, false, true), (yes, true, false));

    /// <summary>Asks with any number of buttons. The result of closing the window is the type's zero value.</summary>
    public static Task<T> ChooseAsync<T>(Window owner, string title, string text, params (string Text, T Result, bool IsDefault)[] choices) =>
        Open(owner, title, text, null, choices);

    /// <summary>Asks for one line of text. Null when the user cancels.</summary>
    public static async Task<string?> AskTextAsync(Window owner, string title, string text, string value)
    {
        var box = new TextBox { Text = value, Width = 320, MaxLength = 100 };
        return await Open(owner, title, text, box, ("取消", false, false), ("確定", true, true)) ? box.Text ?? "" : null;
    }

    /// <summary>Null when the user cancels.</summary>
    public static async Task<string?> AskPasswordAsync(Window owner, string name, bool wrongBefore)
    {
        var box = new TextBox { PasswordChar = '●', Width = 320 };
        var ok = await Open(owner, "需要密碼", wrongBefore ? $"{name} 的密碼不正確，請再試一次。" : $"{name} 有密碼保護，請輸入密碼。",
            box, ("取消", false, false), ("開啟", true, true));
        return ok ? box.Text ?? "" : null;
    }

    private static Task<T> Open<T>(Window owner, string title, string text, Control? extra, params (string Text, T Result, bool IsDefault)[] choices)
    {
        var window = new Window
        {
            Title = title, SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var (label, result, isDefault) in choices)
        {
            var button = new Button { Content = label, IsDefault = isDefault, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Classes.Add(isDefault ? "primary" : "quiet");
            button.Click += (_, _) => window.Close(result);
            buttons.Children.Add(button);
        }
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        // Keep the input and choices in view even when there are many reasons to list.
        var screen = owner.Screens.ScreenFromWindow(owner);
        panel.Children.Add(new ScrollViewer
        {
            MaxHeight = screen is null ? 360 : screen.WorkingArea.Height / screen.Scaling * 0.55,
            MaxWidth = 460, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, AllowAutoHide = false,
            IsTabStop = false, Focusable = false,
            Content = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
        });
        if (extra is not null)
        {
            panel.Children.Add(extra);
            window.Opened += (_, _) => extra.Focus();
        }
        panel.Children.Add(buttons);
        window.Content = panel;
        window.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) window.Close(); };
        return window.ShowDialog<T>(owner);
    }
}
