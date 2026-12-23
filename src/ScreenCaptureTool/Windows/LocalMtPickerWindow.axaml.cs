using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace ScreenCaptureTool.Windows;

public enum LocalMtPickerResult
{
    Cancel = 0,
    DownloadLite = 1,
    DownloadPro = 2,
    OpenSettings = 3,
}

/// <summary>
/// 首次使用本地翻译时弹出的模型包选择窗：轻量包（Opus-MT + 背景修复，约 147 MB，仅英→中）与高精包（混元 Hy-MT3 + 背景修复，约 574 MB，102 语种）。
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
        var accent = this.FindResource("SctAccentBrush") as IBrush ?? Brushes.MediumSlateBlue;
        var softBorder = this.FindResource("SctSoftBorderBrush") as IBrush ?? Brushes.Gray;

        CardLite.BorderBrush = _selectedPro ? softBorder : accent;
        CardPro.BorderBrush = _selectedPro ? accent : softBorder;
        BtnDownload.Content = _selectedPro ? "下载高精包" : "下载轻量包";
        TxtSelectedNote.Text = _selectedPro
            ? "已选高精包：下载完成后在独立子进程中按需运行，空闲 2 分钟自动退出归还全部内存。"
            : "已选轻量包：请确认你只需要「英语 → 中文」翻译；若需日/韩/中译英等语言，请选择高精包或在线翻译。";
    }

    private void OnSelectLiteClick(object? sender, PointerPressedEventArgs e)
    {
        _selectedPro = false;
        UpdateSelectionUi();
    }

    private void OnSelectProClick(object? sender, PointerPressedEventArgs e)
    {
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
