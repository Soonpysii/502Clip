using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native;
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

        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += (_, _) => FocusTitleInput();
        ContentRendered += (_, _) => FocusTitleInput();
    }

    private void FocusTitleInput()
    {
        Activate();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            Win32WindowStyles.ForceForegroundWindow(hwnd);
        TitleTextBox.Focus();
        Keyboard.Focus(TitleTextBox);
        TitleTextBox.SelectAll();
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CancelButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && (TitleTextBox.IsKeyboardFocusWithin || NoteTextBox.IsKeyboardFocusWithin))
        {
            SaveButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void SelectScope(PinScope scope)
    {
        var tag = scope switch
        {
            PinScope.GlobalPinned => "AppPinned",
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
