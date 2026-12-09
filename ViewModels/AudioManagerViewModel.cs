using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CallRecording.Models;
using CallRecording.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CallRecording.Services;
using MySharedProject.Model;

namespace CallRecording.ViewModels
{
    public class AudioFileInfo
    {
        public string FileName { get; set; }
        public string FilePath { get; set; }
        public string FileSize { get; set; }
        public string RecordTime { get; set; }
        public string Format { get; set; }
        public DateTime CreationTime { get; set; }
    }

    public partial class AudioManagerViewModel : ObservableObject
    {
        private readonly Logms _logms;
        private readonly IDialogService _dialogs;
        private string recordingsFolder;
        /// <summary>目录扫描结果缓存：搜索只做内存过滤，不再每次重新扫盘</summary>
        private readonly List<AudioFileInfo> _allFiles = new();
        [ObservableProperty] private ObservableCollection<AudioFileInfo> audioFiles;
        [ObservableProperty] private string searchText;
        [ObservableProperty] private string selectedFormat;
        [ObservableProperty] private DateTime? startDate;
        [ObservableProperty] private DateTime? endDate;
        [ObservableProperty] private string statusText;
        [ObservableProperty] private string totalFilesText;

        public List<string> AudioFormats { get; } = new List<string> { "全部", "MP3", "WAV" };

        public IRelayCommand SearchCommand { get; }
        public IRelayCommand<AudioFileInfo> PlayCommand { get; }
        public IRelayCommand<AudioFileInfo> ExportCommand { get; }
        public IRelayCommand<AudioFileInfo> DeleteCommand { get; }
        public IRelayCommand<AudioFileInfo> RenameCommand { get; }

        public AudioManagerViewModel(Logms logms, IDialogService dialogs)
        {
            this._logms = logms;
            _dialogs = dialogs;

            // 设置默认值
            SelectedFormat = "全部";
            StartDate = DateTime.Now.AddMonths(-1);
            EndDate = DateTime.Now;
            AudioFiles = new ObservableCollection<AudioFileInfo>();

            // 设置录音文件夹路径
            recordingsFolder = ConfigurationHelper.GetSetting("OutputDirectory");
            if (string.IsNullOrWhiteSpace(recordingsFolder) || recordingsFolder == "NULL")
            {
                recordingsFolder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Recordings");
            }

            // 确保文件夹存在。配置目录暂时不可用（U盘/网络盘离线、权限）时本页回退到程序目录，
            // 与 RecordingService.LoadSettings 的实际落盘位置保持一致；绝不改写用户配置。
            if (!Directory.Exists(recordingsFolder))
            {
                try
                {
                    Directory.CreateDirectory(recordingsFolder);
                }
                catch
                {
                    recordingsFolder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Recordings");
                    try
                    {
                        Directory.CreateDirectory(recordingsFolder);
                    }
                    catch
                    {
                        // 连程序目录都建不出来时让后续扫描返回空列表，不能因此让整个页面加载失败
                    }
                }
            }

            // 初始化命令
            SearchCommand = new RelayCommand(ExecuteSearch);
            PlayCommand = new RelayCommand<AudioFileInfo>(ExecutePlay);
            ExportCommand = new RelayCommand<AudioFileInfo>(ExecuteExport);
            DeleteCommand = new RelayCommand<AudioFileInfo>(ExecuteDelete);
            RenameCommand = new RelayCommand<AudioFileInfo>(ExecuteRename);

            // 目录扫描放到后台：录音文件多时同步扫盘会让“录音文件”页首次打开卡住
            _ = LoadAudioFilesAsync();
        }

        /// <summary>
        /// 后台扫描录音目录，回到 UI 线程填充集合。
        /// 扫描结果同时缓存到 _allFiles，搜索只做内存过滤。
        /// </summary>
        private async Task LoadAudioFilesAsync()
        {
            try
            {
                RunOnUi(() =>
                {
                    StatusText = "正在加载文件...";
                    AudioFiles.Clear();
                });

                if (!Directory.Exists(recordingsFolder))
                {
                    RunOnUi(() =>
                    {
                        _allFiles.Clear();
                        TotalFilesText = "共 0 个文件";
                        StatusText = "录音文件夹不存在";
                    });
                    return;
                }

                string folder = recordingsFolder;
                List<AudioFileInfo> files = await Task.Run(() => ScanFiles(folder)).ConfigureAwait(false);

                RunOnUi(() =>
                {
                    _allFiles.Clear();
                    _allFiles.AddRange(files);
                    AudioFiles.Clear();
                    foreach (AudioFileInfo file in files) AudioFiles.Add(file);
                    TotalFilesText = $"共 {AudioFiles.Count} 个文件";
                    StatusText = "文件加载完成";
                });
            }
            catch (Exception ex)
            {
                _logms.LogMessage($"加载音频文件时出错: {ex.Message}", "文件管理");
                RunOnUi(() => StatusText = "加载文件时出错");
            }
        }

        private static List<AudioFileInfo> ScanFiles(string folder)
        {
            return Directory.GetFiles(folder, "*.*")
                .Where(f => f.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                .Select(CreateFileInfo)
                .OrderByDescending(f => f.CreationTime)
                .ToList();
        }

        private static AudioFileInfo CreateFileInfo(string file)
        {
            var fileInfo = new FileInfo(file);
            return new AudioFileInfo
            {
                FileName = fileInfo.Name,
                FilePath = fileInfo.FullName,
                FileSize = FormatFileSize(fileInfo.Length),
                Format = fileInfo.Extension.TrimStart('.').ToUpper(),
                CreationTime = fileInfo.CreationTime,
                RecordTime = fileInfo.CreationTime.ToString("yyyy-MM-dd HH:mm:ss")
            };
        }

        private static void RunOnUi(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess()) action();
            else dispatcher.Invoke(action);
        }

        private void ExecuteSearch()
        {
            try
            {
                StatusText = "正在搜索...";

                IEnumerable<AudioFileInfo> filteredFiles = _allFiles;

                // 应用格式过滤
                if (SelectedFormat != "全部")
                {
                    filteredFiles = filteredFiles.Where(f =>
                        f.Format.Equals(SelectedFormat, StringComparison.OrdinalIgnoreCase));
                }

                // 应用日期过滤
                if (StartDate.HasValue)
                {
                    filteredFiles = filteredFiles.Where(f => f.CreationTime.Date >= StartDate.Value.Date);
                }

                if (EndDate.HasValue)
                {
                    filteredFiles = filteredFiles.Where(f => f.CreationTime.Date <= EndDate.Value.Date);
                }

                // 应用搜索文本过滤
                if (!string.IsNullOrWhiteSpace(SearchText))
                {
                    filteredFiles = filteredFiles.Where(f =>
                        f.FileName.IndexOf(SearchText, StringComparison.OrdinalIgnoreCase) >= 0);
                }

                // 更新UI
                AudioFiles.Clear();
                foreach (AudioFileInfo file in filteredFiles) AudioFiles.Add(file);

                TotalFilesText = $"共 {AudioFiles.Count} 个文件";
                StatusText = "搜索完成";
            }
            catch (Exception ex)
            {
                _logms.LogMessage($"搜索音频文件时出错: {ex.Message}", "文件管理");
                StatusText = "搜索文件时出错";
            }
        }

        private void ExecutePlay(AudioFileInfo audioFile)
        {
            if (audioFile == null) return;

            try
            {
                var playerWindow = new AudioPlayerWindow();
                var playerViewModel = new AudioPlayerViewModel(_logms);
                playerWindow.DataContext = playerViewModel;
                playerViewModel.LoadFile(audioFile.FilePath);
                // 窗口关闭时必须 Dispose：只调 CleanupAudio 会留下 200ms 的 DispatcherTimer 一直跑，
                // 播放器 ViewModel 与窗口对象都无法被回收。
                playerWindow.Closed += (s, e) => playerViewModel.Dispose();
                playerWindow.Show();

                StatusText = $"正在播放: {audioFile.FileName}";
            }
            catch (Exception ex)
            {
                _logms.LogMessage($"播放音频文件时出错: {ex.Message}", "文件管理");
                StatusText = "播放文件时出错";
            }
        }

        private void ExecuteExport(AudioFileInfo audioFile)
        {
            if (audioFile == null) return;

            try
            {
                string filter = audioFile.Format == "MP3" ? "MP3 文件 (*.mp3)|*.mp3" : "WAV 文件 (*.wav)|*.wav";
                string? target = _dialogs.ChooseSaveFile(audioFile.FileName, filter, "导出录音文件");
                if (!string.IsNullOrWhiteSpace(target))
                {
                    File.Copy(audioFile.FilePath, target, true);
                    StatusText = $"文件已导出至: {target}";
                    _logms.LogMessage($"文件已导出至: {target}", "文件管理");
                }
            }
            catch (Exception ex)
            {
                _logms.LogMessage($"导出音频文件时出错: {ex.Message}", "文件管理");
                StatusText = "导出文件时出错";
            }
        }

        private void ExecuteDelete(AudioFileInfo audioFile)
        {
            if (audioFile == null) return;

            try
            {
                if (_dialogs.Confirm($"确定要删除文件 {audioFile.FileName} 吗？此操作不可撤销。", "确认删除"))
                {
                    File.Delete(audioFile.FilePath);
                    AudioFiles.Remove(audioFile);
                    TotalFilesText = $"共 {AudioFiles.Count} 个文件";
                    StatusText = $"已删除: {audioFile.FileName}";
                    _logms.LogMessage($"已删除文件: {audioFile.FileName}", "文件管理");
                }
            }
            catch (Exception ex)
            {
                _logms.LogMessage($"删除音频文件时出错: {ex.Message}", "文件管理");
                StatusText = "删除文件时出错";
            }
        }

        private void ExecuteRename(AudioFileInfo audioFile)
        {
            if (audioFile == null) return;

            try
            {
                // 创建输入对话框
                var inputDialog = new Window
                {
                    Title = "重命名文件",
                    Width = 400,
                    Height = 150,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    ResizeMode = ResizeMode.NoResize
                };

                var grid = new Grid();
                grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Auto) });
                grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Auto) });
                grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Auto) });

                var label = new Label { Content = "请输入新文件名:" };
                Grid.SetRow(label, 0);

                var textBox = new TextBox
                {
                    Margin = new Thickness(5),
                    Text = Path.GetFileNameWithoutExtension(audioFile.FileName)
                };
                Grid.SetRow(textBox, 1);

                var buttonPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 10, 0, 0)
                };

                var okButton = new Button
                {
                    Content = "确定",
                    Width = 75,
                    Margin = new Thickness(0, 0, 5, 0),
                    IsDefault = true
                };
                okButton.Click += (s, e) => { inputDialog.DialogResult = true; };

                var cancelButton = new Button
                {
                    Content = "取消",
                    Width = 75,
                    IsCancel = true
                };

                buttonPanel.Children.Add(okButton);
                buttonPanel.Children.Add(cancelButton);
                Grid.SetRow(buttonPanel, 2);

                grid.Children.Add(label);
                grid.Children.Add(textBox);
                grid.Children.Add(buttonPanel);

                inputDialog.Content = grid;

                // 显示对话框并获取结果
                if (inputDialog.ShowDialog() == true)
                {
                    string newFileName = textBox.Text.Trim();

                    // 验证文件名
                    if (string.IsNullOrEmpty(newFileName))
                    {
                        _dialogs.ShowError("文件名不能为空", "错误");
                        return;
                    }

                    // 检查是否包含非法字符
                    char[] invalidChars = Path.GetInvalidFileNameChars();
                    if (newFileName.IndexOfAny(invalidChars) >= 0)
                    {
                        _dialogs.ShowError("文件名包含非法字符", "错误");
                        return;
                    }

                    string extension = Path.GetExtension(audioFile.FileName);
                    string newFullFileName = $"{newFileName}{extension}";
                    string? sourceDirectory = Path.GetDirectoryName(audioFile.FilePath);
                    if (string.IsNullOrEmpty(sourceDirectory))
                    {
                        _dialogs.ShowError("无法确定文件所在目录", "错误");
                        return;
                    }

                    string newFilePath = Path.Combine(sourceDirectory, newFullFileName);

                    // 检查文件是否已存在
                    if (File.Exists(newFilePath) && !string.Equals(audioFile.FilePath, newFilePath,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        _dialogs.ShowError("同名文件已存在", "错误");
                        return;
                    }

                    // 重命名文件
                    File.Move(audioFile.FilePath, newFilePath);

                    // 更新AudioFileInfo对象
                    audioFile.FileName = newFullFileName;
                    audioFile.FilePath = newFilePath;

                    // 刷新列表（触发UI更新）
                    var index = AudioFiles.IndexOf(audioFile);
                    if (index >= 0)
                    {
                        AudioFiles[index] = audioFile;
                    }

                    StatusText = $"文件已重命名为: {newFullFileName}";
                    _logms.LogMessage($"文件已重命名为: {newFullFileName}", "文件管理");
                }
            }
            catch (Exception ex)
            {
                _logms.LogMessage($"重命名音频文件时出错: {ex.Message}", "文件管理");
                StatusText = "重命名文件时出错";
            }
        }

        private static string FormatFileSize(long bytes)
        {
            string[] suffixes = { "B", "KB", "MB", "GB" };
            int counter = 0;
            double number = bytes;

            while (number > 1024 && counter < suffixes.Length - 1)
            {
                number /= 1024;
                counter++;
            }

            return $"{number:0.##} {suffixes[counter]}";
        }
    }
}