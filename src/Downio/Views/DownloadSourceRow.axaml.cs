using System;
using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Downio.Services;

namespace Downio.Views;

public partial class DownloadSourceRow : UserControl
{
    public event EventHandler<bool>? EditingChanged;

    public bool IsEditing => Editor.IsVisible;

    public DownloadSourceRow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            UpdateMirror.Changed += Refresh;
            Refresh();
        };
        Unloaded += (_, _) => UpdateMirror.Changed -= Refresh;
    }

    private void Refresh()
    {
        Automatic.IsVisible = UpdateMirror.Current == null;
        SourceLabel.Text = UpdateMirror.Current;
        ToolTip.SetTip(SourceLabel, SourceLabel.Text);
        bool wasEditing = Editor.IsVisible;
        Editor.IsVisible = false;
        EditButton.IsVisible = true;
        if (wasEditing)
            EditingChanged?.Invoke(this, false);
    }

    private void Edit(object? sender, RoutedEventArgs e)
    {
        Address.Text = UpdateMirror.Current ?? "";
        SaveError.IsVisible = ErrorMessage.IsVisible = false;
        Editor.IsVisible = true;
        EditButton.IsVisible = false;
        EditingChanged?.Invoke(this, true);
        Address.Focus();
        Address.SelectAll();
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Refresh();

    private void HandleKey(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true;
        if (e.Key == Key.Enter) Save(sender, e);
        else Refresh();
    }

    private void Save(object? sender, RoutedEventArgs e)
    {
        try { UpdateMirror.Save(Address.Text); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage.IsVisible = ex is ArgumentException;
            SaveError.IsVisible = ex is not ArgumentException;
        }
    }
}
