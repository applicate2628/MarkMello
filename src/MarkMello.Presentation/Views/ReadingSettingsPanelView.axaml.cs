using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MarkMello.Presentation.ViewModels;

namespace MarkMello.Presentation.Views;

public partial class ReadingSettingsPanelView : UserControl
{
    public ReadingSettingsPanelView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Enter is one of the width entry's two commit events (focus loss is the
    /// other). Handled, so a committed width does not also bubble out of the
    /// panel as an unrelated activation; every other key — including the
    /// Ctrl+, that toggles this panel — is left alone.
    /// </summary>
    private void OnContentWidthEntryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        CommitContentWidthEntry(sender);
        e.Handled = true;
    }

    private void OnContentWidthEntryLostFocus(object? sender, RoutedEventArgs e)
        => CommitContentWidthEntry(sender);

    private void CommitContentWidthEntry(object? sender)
    {
        if (sender is not TextBox entry || DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        // Push the field's own text down before committing rather than trusting
        // the binding to have already done it: whether a TextBox.Text binding
        // updates its source per keystroke or on focus loss is a framework
        // default, and this handler must not silently depend on which one is in
        // force. The setter records a draft and commits nothing, so this stays a
        // no-op when the binding is already in step.
        viewModel.ContentWidthText = entry.Text ?? string.Empty;
        viewModel.CommitContentWidthText();
    }
}
