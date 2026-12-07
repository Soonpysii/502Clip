using System.Windows;
using System.Windows.Controls;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.Views.Controllers;

namespace AgyClip.Views;

public partial class SnippetEditorWindow : Window
{
    public string? ResultTitle { get; private set; }
    public string? ResultNote { get; private set; }
    public string? ResultContent { get; private set; }
    public PinScope ResultPinScope { get; private set; } = PinScope.AppPinned;

    private readonly bool _isContentEditable;

    public SnippetEditorWindow(
        string currentAppDisplayName,
        ClipItem? editingItem = null,
        PinScope defaultScope = PinScope.AppPinned)
    {
        InitializeComponent();
        ThemeBridge.ApplyTitleBar(this);
        AppIconCoordinator.ApplyCurrentToWindow(this);

        CurrentAppScopeItem.Content = AppLocalization.F("Str_EditorScopeAppPinned", currentAppDisplayName);

        if (editingItem is null)
        {
            Title = AppLocalization.T("Str_EditorTitleNew");
            _isContentEditable = true;
            SelectScope(defaultScope);
        }
        else
        {
            Title = AppLocalization.T("Str_EditorTitleEdit");
            TitleTextBox.Text = editingItem.Title ?? string.Empty;
            NoteTextBox.Text = editingItem.Note ?? string.Empty;
            _isContentEditable = editingItem.ContentType is ClipContentType.Text or ClipContentType.Code;
            ContentTextBox.Text = editingItem.PlainText ?? editingItem.PreviewText;
            ContentTextBox.IsReadOnly = !_isContentEditable;
            if (!_isContentEditable)
            {
                ContentTextBox.Opacity = 0.72;
                BinaryHintText.Visibility = Visibility.Visible;
            }
            SelectScope(editingItem.PinScope);
        }

        Loaded += (_, _) =>
        {
            if (editingItem is null)
                TitleTextBox.Focus();
            else if (_isContentEditable)
                ContentTextBox.Focus();
            else
                TitleTextBox.Focus();
        };
    }

    private void SelectScope(PinScope scope)
    {
        var tag = scope switch
        {
            PinScope.GlobalPinned => "GlobalPinned",
            PinScope.AppPinned => "AppPinned",
            _ => "None"
        };

        foreach (ComboBoxItem item in ScopeComboBox.Items)
        {
            if (string.Equals(item.Tag as string, tag, StringComparison.Ordinal))
            {
                ScopeComboBox.SelectedItem = item;
                return;
            }
        }
        ScopeComboBox.SelectedIndex = 0;
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isContentEditable && string.IsNullOrEmpty(ContentTextBox.Text))
        {
            System.Windows.MessageBox.Show(this, AppLocalization.T("Str_EditorEmptyContent"), AppLocalization.T("Str_PromptTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            ContentTextBox.Focus();
            return;
        }

        ResultTitle = TitleTextBox.Text.Trim();
        ResultNote = NoteTextBox.Text.Trim();
        ResultContent = _isContentEditable ? ContentTextBox.Text : null;

        var selectedTag = (ScopeComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        ResultPinScope = selectedTag switch
        {
            "GlobalPinned" => PinScope.GlobalPinned,
            "AppPinned" => PinScope.AppPinned,
            _ => PinScope.None
        };

        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
