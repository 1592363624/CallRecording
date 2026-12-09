using System.Windows;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace CallRecording.Services;

/// <summary>
/// 对话框抽象。ViewModel 不再直接 new MessageBox/FolderBrowserDialog，
/// 既避免 UI 与业务逻辑耦合，也让命令逻辑可以在测试里替换成假实现。
/// </summary>
public interface IDialogService
{
    bool Confirm(string message, string title);
    void ShowInfo(string message, string title);
    void ShowError(string message, string title);
    string? ChooseFolder(string description, string selectedPath);
    string? ChooseSaveFile(string fileName, string filter, string title);
}

/// <summary>WPF/WinForms 实现。所有对话框都在调用线程上同步弹出。</summary>
public sealed class WpfDialogService : IDialogService
{
    public bool Confirm(string message, string title)
    {
        return MessageBox.Show(message, title, MessageBoxButton.OKCancel, MessageBoxImage.Question)
               == MessageBoxResult.OK;
    }

    public void ShowInfo(string message, string title)
    {
        MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    public void ShowError(string message, string title)
    {
        MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);
    }

    public string? ChooseFolder(string description, string selectedPath)
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = description,
            SelectedPath = selectedPath
        };

        return dialog.ShowDialog() == Forms.DialogResult.OK ? dialog.SelectedPath : null;
    }

    public string? ChooseSaveFile(string fileName, string filter, string title)
    {
        var dialog = new SaveFileDialog
        {
            FileName = fileName,
            Filter = filter,
            Title = title
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }
}
