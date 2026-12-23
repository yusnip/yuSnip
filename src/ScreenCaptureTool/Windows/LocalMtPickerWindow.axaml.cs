using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace ScreenCaptureTool.Windows;

public enum LocalMtPickerResult
{
    Cancel = 0,
    DownloadLite = 1,
    DownloadPro = 2,
    OpenSettings = 3,
}

/// <summary>
/// 首次使用本地翻译时弹出的模型包选择窗：高精包（腾讯混元 Hy-MT3 + LaMa，约 574 MB，102 语种）与轻量包（Mozilla Bergamot + LaMa，约 151 MB，中英双向）。
/// </summary>
public partial class LocalMtPickerWindow : Window
{
    private bool _selectedPro = true;

    public LocalMtPickerResult Result { get; private set; } = LocalMtPickerResult.Cancel;

    public LocalMtPickerWindow() : this(preferLite: false) { }

    public LocalMtPickerWindow(bool preferLite)
    {
        InitializeComponent();
        _selectedPro = !preferLite;
        UpdateSelectionUi();
    }

    private void UpdateSelectionUi()
    {
        RowPro.Classes.Set("selected", _selectedPro);
        RowLite.Classes.Set("selected", !_selectedPro);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;

        switch (e.Key)
        {
            case Key.Escape:
                Result = LocalMtPickerResult.Cancel;
                Close();
                e.Handled = true;
                break;
            case Key.Enter:
                Result = _selectedPro ? LocalMtPickerResult.DownloadPro : LocalMtPickerResult.DownloadLite;
                Close();
                e.Handled = true;
                break;
            case Key.Up:
            case Key.Down:
                _selectedPro = !_selectedPro;
                UpdateSelectionUi();
                e.Handled = true;
                break;
        }
    }

    private void OnSelectLiteClick(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _selectedPro = false;
        UpdateSelectionUi();
    }

    private void OnSelectProClick(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _selectedPro = true;
        UpdateSelectionUi();
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        Result = _selectedPro ? LocalMtPickerResult.DownloadPro : LocalMtPickerResult.DownloadLite;
        Close();
    }

    private void OnOpenSettingsClick(object? sender, RoutedEventArgs e)
    {
        Result = LocalMtPickerResult.OpenSettings;
        Close();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Result = LocalMtPickerResult.Cancel;
        Close();
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }
}
