using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using TheCelestialDiviner.Helpers;
using TheCelestialDiviner.Services;
using TheCelestialDiviner.ViewModels;

namespace TheCelestialDiviner.Views;

/// <summary>
/// 语音设置模态框：按主题独立设置语音方案（顶部主题选择器 → 该主题的开启 / 关闭 / 方案切换三行）。
/// 下拉列表 = 该主题的配套默认音频（高松灯 / 墨提斯）+ 程序目录候选音频 + 已导入的自定义音频；
/// 也可用「导入…」从任意位置选择文件——选择即复制到语音目录：编辑当前主题立即生效，
/// 编辑其他主题在切换到该主题时生效。支持试听（独立播放器，任意主题可试听）与重置回主题配套默认。
/// </summary>
public partial class VoiceSettingsWindow : Window
{
    private readonly MainViewModel _vm;

    /// <summary>正在编辑的主题下标（0/1/2 ↔ 默认主题 / 衍天高手 / 莫问高手；默认 = 当前激活主题）。</summary>
    private int _editThemeIndex;

    /// <summary>下拉项类型：默认音频 / 程序目录候选音频 / 已导入的自定义音频。</summary>
    private enum CueOptionKind
    {
        Default,
        Candidate,
        Imported,
    }

    /// <summary>下拉项：显示名 + 类型 + 候选文件路径（仅 Candidate 非空）。
    /// ToString 返回显示名 —— 即便模板 / DisplayMemberPath 缺失也只会显示短名，绝不落到路径。</summary>
    private sealed record CueOption(string Label, CueOptionKind Kind, string? CandidatePath = null)
    {
        public override string ToString() => Label;
    }

    /// <summary>每行的下拉与重置按钮（选择 / 导入 / 重置后刷新）。</summary>
    private readonly Dictionary<SoundCue, (ComboBox Picker, Button Reset)> _rows = new();

    /// <summary>正在程序化刷新下拉（抑制 SelectionChanged 回调，防"刷新 → 选择变更 → 再刷新"递归）。</summary>
    private bool _refreshing;

    /// <summary>本次试听点击是否尚未出结果（失败弹窗去重：同步装载失败与异步 MediaFailed
    /// 双路径，同一次点击至多弹一个窗）。</summary>
    private bool _awaitingPreviewResult;

    public VoiceSettingsWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        _vm.PreviewFailed += OnPreviewFailed;   // 试听装载 / 解码失败即时弹窗（可复制错误码上报）
        Closed += (_, _) => _vm.PreviewFailed -= OnPreviewFailed;
        _editThemeIndex = SectThemes.IndexOf(vm.CurrentLook.Theme);
        ThemePicker.ItemsSource = SectThemes.All.Select(t => t.DisplayName).ToList();
        ThemePicker.SelectionChanged += (_, _) =>
        {
            if (ThemePicker.SelectedIndex < 0) return;
            _editThemeIndex = ThemePicker.SelectedIndex;
            foreach (var cue in _rows.Keys) RefreshRow(cue);
        };
        ThemePicker.SelectedIndex = _editThemeIndex;   // 回调时 _rows 尚为空，无副作用
        AddRow(SoundCue.Start, "开启语音");
        AddRow(SoundCue.Stop, "关闭语音");
        AddRow(SoundCue.Cycle, "方案切换语音");
        foreach (var cue in _rows.Keys) RefreshRow(cue);
    }

    /// <summary>构建一行：用途标题 + 音频下拉列表 + 导入 / 试听 / 重置按钮。</summary>
    private void AddRow(SoundCue cue, string title)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = title,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(label, 0);
        grid.Children.Add(label);

        // 音频下拉列表：默认（内嵌）/ 程序目录候选音频 / 当前已导入的自定义音频。
        var picker = new ComboBox
        {
            Height = 26,
            MinWidth = 200,
            MaxWidth = 260,          // 短名显示；超长名截断，不撑宽对话框
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 10, 0),
            Style = (Style)Application.Current.Resources["RoundedComboStyle"],
            ToolTip = "可选音频：该主题的配套默认音频（随主题：高松灯 / 墨提斯）、程序目录里的候选音频"
                      + "（把音频文件放到程序目录即可出现）、以及已导入的自定义音频；选择即复制到语音目录"
                      + "（当前主题立即生效，其他主题在切换到该主题时生效）",
        };
        picker.SelectionChanged += (_, _) => OnPick(cue);
        Grid.SetColumn(picker, 1);
        grid.Children.Add(picker);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        var import = MakeButton("导入");
        import.Click += (_, _) => OnImport(cue);
        var preview = MakeButton("试听");
        preview.Click += (_, _) => OnPreview(cue);
        var reset = MakeButton("重置");
        reset.Click += (_, _) => OnReset(cue);
        buttons.Children.Add(import);
        buttons.Children.Add(preview);
        buttons.Children.Add(reset);
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(buttons);

        RowsPanel.Children.Add(grid);
        _rows[cue] = (picker, reset);
    }

    private static Button MakeButton(string text) => new()
    {
        Content = text,
        Height = 26,
        MinWidth = 54,
        Margin = new Thickness(6, 0, 0, 0),
        Style = (Style)Application.Current.Resources["IconButtonStyle"]
    };

    /// <summary>导入：选择音频文件 → VM 复制到语音目录并热应用；失败弹出原因。</summary>
    private void OnImport(SoundCue cue)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"选择{MainViewModel.VoiceCueName(cue)}语音",
            Filter = "音频文件|*.mp3;*.wav;*.m4a;*.aac;*.wma|所有文件|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != true) return;

        var error = _vm.ImportThemeVoice(_editThemeIndex, cue, dlg.FileName);
        if (error is not null)
        {
            MessageBox.Show(this, $"导入失败：{error}", "语音设置",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        RefreshRow(cue);
    }

    /// <summary>试听：音量为 0 或找不到音频文件时明确提示（带错误码）；装载 / 解码失败由
    /// <see cref="OnPreviewFailed"/> 弹窗——此前“文件在、音量正常、播放器打不开”这条路
    /// 只有日志，界面零反馈，用户无从知晓更无从上报。</summary>
    private void OnPreview(SoundCue cue)
    {
        if (_vm.SoundVolume <= 0)
        {
            MessageBox.Show(this,
                "[VC-05] 提示语音音量为 0%：试听也不会有声音。\n请先点主界面底栏的音量图标把音量调高。",
                "语音设置", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _awaitingPreviewResult = true;
        if (_vm.PreviewThemeVoice(_editThemeIndex, cue)) return;
        _awaitingPreviewResult = false;
        MessageBox.Show(this,
            $"[VC-04] 没有找到{MainViewModel.VoiceCueName(cue)}语音的音频文件（{_vm.VoiceDefaultLabel(_editThemeIndex, cue)}）。\n"
            + "可以把配套音频放回程序目录（与 exe 同级），或点「导入…」选择自己的音频文件。",
            "语音设置", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>试听装载 / 解码失败弹窗：错误码 + 系统错误码（HRESULT）+ 诊断行。
    /// 标准 MessageBox 支持按 Ctrl+C 整体复制——用户原样转给开发者即可定位，
    /// 不再需要引导用户去翻日志文件。每次试听点击至多弹一个（<see cref="_awaitingPreviewResult"/>）。</summary>
    private void OnPreviewFailed(VoiceError error)
    {
        if (!_awaitingPreviewResult) return;
        _awaitingPreviewResult = false;
        MessageBox.Show(this,
            $"试听播放失败 {error.Code}。\n{error.Hint}\n\n"
            + "——按 Ctrl+C 复制本弹窗全部文字，原样发给开发者即可定位——\n"
            + $"{error.Report}\n{_vm.VoiceDiagnostics()}",
            "语音设置", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>刷新顶部警示条：音量为 0 / 无输出设备 / 配套音频缺失 / 自定义音频文件丢失 /
    /// m4a·aac·wma 遇到缺少 WMP 组件的系统 / 本次运行最近一条语音错误（无问题则隐藏）。</summary>
    private void UpdateWarnings()
    {
        var warning = _vm.VoiceSetupWarning(_editThemeIndex);
        WarnText.Text = warning ?? "";
        WarnBar.Visibility = string.IsNullOrEmpty(warning) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>重置：删除自定义音频并恢复该主题的配套默认（未设置时按钮禁用）。</summary>
    private void OnReset(SoundCue cue)
    {
        if (!_vm.HasThemeVoice(_editThemeIndex, cue)) return;
        _vm.ResetThemeVoice(_editThemeIndex, cue);
        RefreshRow(cue);
    }

    /// <summary>刷新某行的下拉列表（主题配套默认 + 程序目录候选 + 当前自定义）与重置按钮可用态。
    /// 显示名一律精简：去路径、去扩展名、去用途前缀（改用途前缀匹配仍用完整文件名）；
    /// “默认音频”项随所编辑主题标注配套来源（高松灯 / 墨提斯）。</summary>
    private void RefreshRow(SoundCue cue)
    {
        if (!_rows.TryGetValue(cue, out var row)) return;
        var stored = _vm.HasThemeVoice(_editThemeIndex, cue) ? _vm.ThemeVoiceStoredName(_editThemeIndex, cue) : "";
        var original = SoundCueService.OriginalFileName(cue, stored);   // "{前缀}_原文件名" → 原文件名

        var options = new List<CueOption> { new(_vm.VoiceDefaultLabel(_editThemeIndex, cue), CueOptionKind.Default) };
        var selected = 0;
        foreach (var path in SoundCueService.ScanCandidates())
        {
            options.Add(new CueOption(SoundCueService.ShortDisplayName(path), CueOptionKind.Candidate, path));
            // 已导入项：按原文件名回填候选选中态（存储名 = "{用途前缀}_{原文件名}"）
            if (original.Length > 0 &&
                string.Equals(Path.GetFileName(path), original, StringComparison.OrdinalIgnoreCase))
                selected = options.Count - 1;
        }
        if (original.Length > 0 && selected == 0)
        {
            // 手动导入且来源不在程序目录：单独成项（短名 + （已导入））
            options.Add(new CueOption($"{SoundCueService.ShortDisplayName(original)}（已导入）", CueOptionKind.Imported));
            selected = options.Count - 1;
        }

        _refreshing = true;
        try
        {
            row.Picker.ItemsSource = options;
            row.Picker.DisplayMemberPath = nameof(CueOption.Label);   // 必须显式指定：缺失会落到 ToString/路径
            row.Picker.SelectedIndex = selected;
        }
        finally
        {
            _refreshing = false;
        }
        row.Reset.IsEnabled = _vm.HasThemeVoice(_editThemeIndex, cue);
        UpdateWarnings();   // 警示条随行状态刷新（音量为 0 / 配套缺失 / 自定义文件丢失）
    }

    /// <summary>
    /// 下拉选择：默认项 → 重置回该主题的配套默认音频；候选音频 → 与「导入…」同效（复制到语音目录，
    /// 编辑当前主题时热应用）；「已导入」项 → 已是当前音频，不做动作。失败（文件被占用等）
    /// 弹提示并回到刷新后的选中态。
    /// </summary>
    private void OnPick(SoundCue cue)
    {
        if (_refreshing) return;   // 程序化刷新期间的选择变更不当作用户操作
        if (!_rows.TryGetValue(cue, out var row)) return;
        if (row.Picker.SelectedItem is not CueOption option) return;

        switch (option.Kind)
        {
            case CueOptionKind.Default:
                if (!_vm.HasThemeVoice(_editThemeIndex, cue)) return;
                _vm.ResetThemeVoice(_editThemeIndex, cue);
                break;

            case CueOptionKind.Candidate:
                var error = _vm.ImportThemeVoice(_editThemeIndex, cue, option.CandidatePath!);
                if (error is not null)
                    MessageBox.Show(this, $"选择失败：{error}", "语音设置",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                break;

            default:
                return;   // 「已导入」项：当前即是，无需处理
        }
        RefreshRow(cue);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
