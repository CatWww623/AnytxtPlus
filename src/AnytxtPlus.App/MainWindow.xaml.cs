using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AnytxtPlus.Core;
using Microsoft.Win32;

namespace AnytxtPlus.App;

public sealed record SourceView(string Id, string Label, string Path);

public partial class MainWindow : Window
{
    private static readonly RuntimeIdentity AppIdentity = RuntimeIdentity.For(typeof(MainWindow).Assembly);
    private readonly Profile profile;
    private readonly PipeClient client;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly System.Windows.Forms.NotifyIcon tray;
    private Settings settings = new();
    private IndexStatus? status;
    private SearchRequest? lastRequest;
    private Preview? preview;
    private readonly List<List<Hit>> resultPages = [];
    private SearchResponse? latestPage;
    private int resultPageIndex;
    private bool refreshingSources;
    private readonly SemaphoreSlim highlightGate = new(1);
    private CancellationTokenSource? highlightCancellation;
    private readonly List<TextRange> matchRanges = [];
    private int currentMatch;
    private bool polling;
    private bool quitting;
    private CancellationTokenSource? searchCancellation;
    private CancellationTokenSource? previewCancellation;
    private int renderVersion;
    public MainWindow()
    {
        var args = Environment.GetCommandLineArgs();
        var profileIndex = Array.IndexOf(args, "--profile");
        profile = new Profile(profileIndex >= 0 && profileIndex + 1 < args.Length ? args[profileIndex + 1] : null);
        client = new(profile);
        InitializeComponent();
        VersionLabel.Text = $"v{AppIdentity.Version}";
        Title = $"AnytxtPlus {VersionLabel.Text} · 本地全文检索";
        UpdateVersionDetails("正在连接后台");
        foreach (var input in new[] { Query, Extension, PathFilter })
        {
            input.TextChanged += SearchCriteriaChanged;
        }
        foreach (var option in new[] { RegexMode, CaseMode, MultilineMode })
        {
            option.Checked += SearchCriteriaChanged;
            option.Unchecked += SearchCriteriaChanged;
        }
        Operator.SelectionChanged += SearchCriteriaChanged;
        SortMode.SelectionChanged += SearchCriteriaChanged;
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome { CaptionHeight = 0, ResizeBorderThickness = new Thickness(6), CornerRadius = new CornerRadius(16), GlassFrameThickness = new Thickness(0) });
        SourceInitialized += (_, _) => ((System.Windows.Interop.HwndSource)PresentationSource.FromVisual(this)).AddHook(Native.AdjustMaximizedBounds);
        using var iconStream = Application.GetResourceStream(new Uri("pack://application:,,,/AnytxtPlus.App;component/Assets/AnytxtPlus.ico")).Stream;
        tray = new() { Icon = new System.Drawing.Icon(iconStream), Text = "AnytxtPlus · 本地全文检索", Visible = true };
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("显示搜索窗口", null, (_, _) => Dispatcher.Invoke(Restore));
        menu.Items.Add("退出界面（保留后台索引）", null, (_, _) => Dispatcher.Invoke(() => { quitting = true; Close(); }));
        menu.Items.Add("退出界面与后台", null, async (_, _) =>
        {
            try
            {
                await client.Call<bool>("stop");
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() => IndexState.Text = "后台不可连接，退出界面：" + ex.Message);
            }
            finally
            {
                Dispatcher.Invoke(() => { quitting = true; Close(); });
            }
        });
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => Dispatcher.Invoke(Restore);
        Closing += (_, e) =>
        {
            if (!quitting)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            timer.Stop();
            searchCancellation?.Cancel();
            previewCancellation?.Cancel();
            tray.Dispose();
            Application.Current.Shutdown();
        };
        StateChanged += (_, _) => MaximizeGlyph.Data = Geometry.Parse(WindowState == WindowState.Maximized ? "M 3,1 L 11,1 11,9 M 1,3 L 9,3 9,11 1,11 Z" : "M 1,1 L 11,1 11,11 1,11 Z");
        Loaded += async (_, _) => await Initialize();
        timer.Tick += async (_, _) => await Poll();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                Query.Focus();
                Query.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                searchCancellation?.Cancel();
            }
        };
    }
    private async Task Initialize()
    {
        try
        {
            try
            {
                settings = await client.Call<Settings>("settings");
            }
            catch (TimeoutException)
            {
                StartHost();
                for (var i = 0; i < 20; i++)
                {
                    await Task.Delay(300);
                    try
                    {
                        settings = await client.Call<Settings>("settings");
                        break;
                    }
                    catch (TimeoutException) when (i < 19)
                    {
                    }
                }
            }
            ApplyTheme();
            RefreshSources();
            await Poll();
            timer.Start();
            Query.Focus();
        }
        catch (Exception ex)
        {
            UpdateVersionDetails("未连接后台");
            IndexState.Text = "无法连接后台：" + ex.Message;
            ThemedMessage.Show(this, "后台索引主机启动失败。\n" + ex.Message, "AnytxtPlus", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
    private void StartHost()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "AnytxtPlus.Host.exe");
        if (!File.Exists(path))
        {
            path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Host", "AnytxtPlus.Host.exe"));
        }
        if (!File.Exists(path))
        {
            var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
            path = Path.Combine(root, "AnytxtPlus.Host", "bin", "Debug", "net10.0-windows10.0.19041.0", "AnytxtPlus.Host.exe");
        }
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("找不到 AnytxtPlus.Host.exe，请使用 scripts/build.ps1 构建并启动。", path);
        }
        var start = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--profile");
        start.ArgumentList.Add(profile.Root);
        Process.Start(start);
    }
    private void UpdateVersionDetails(string hostDetails)
    {
        var details = $"界面 v{AppIdentity.Version}\n{AppIdentity.Path}\n\n{hostDetails}";
        if (!Equals(VersionLabel.ToolTip, details))
        {
            VersionLabel.ToolTip = details;
            System.Windows.Automation.AutomationProperties.SetHelpText(VersionLabel, details);
        }
    }
    private async Task Poll()
    {
        if (polling)
        {
            return;
        }
        polling = true;
        try
        {
            status = await client.Call<IndexStatus>("status");
            UpdateVersionDetails(status.Host is { } host ? $"后台 v{host.Version}{(host.Version == AppIdentity.Version ? "" : "（与界面版本不同）")}\n{host.Path}" : "已连接的后台未提供版本信息");
            var total = status.Processed + status.Pending;
            IndexState.Text = $"{(status.Recovering ? "索引异常，正在恢复" : status.Paused ? "已暂停" : status.Discovering ? "发现文件中" : status.Running ? "正在索引" : "持续监控")}  ·  本次启动已处理 {status.Processed:N0}  ·  待处理 {status.Pending:N0}  ·  新建/更新 {status.Succeeded:N0}  ·  未变化 {status.Unchanged:N0}  ·  可检索文档 {status.Indexed:N0}  ·  问题/跳过 {status.Failed:N0}";
            IndexProgress.IsIndeterminate = status.Discovering;
            IndexProgress.Maximum = Math.Max(1, total);
            IndexProgress.Value = status.Processed;
            ActiveIndexFiles.ItemsSource = status.Workers;
            CurrentFile.Text = status.Message + (!status.Discovering && total > 0 ? $"  ·  当前已知任务 {status.Processed * 100.0 / total:F1}%" : "");
            CurrentFile.ToolTip = status.Message;
            PauseButton.Content = status.Paused ? "恢复索引" : "暂停索引";
        }
        catch (Exception ex)
        {
            UpdateVersionDetails("后台连接已中断");
            IndexState.Text = "后台连接中断：" + ex.Message;
        }
        finally
        {
            polling = false;
        }
    }
    private void RefreshSources()
    {
        var selected = (Sources.SelectedItem as SourceView)?.Id ?? "";
        refreshingSources = true;
        try
        {
            Sources.ItemsSource = new[] { new SourceView("", "全部目录", "搜索所有已启用索引源") }.Concat(settings.Sources.Select(s => new SourceView(s.Id, (s.Enabled ? "" : "已停用 · ") + (Path.GetFileName(s.Path.TrimEnd('\\')) is { Length: > 0 } name ? name : s.Path), s.Path))).ToList();
            Sources.SelectedItem = Sources.Items.Cast<SourceView>().FirstOrDefault(item => item.Id == selected) ?? Sources.Items[0];
        }
        finally
        {
            refreshingSources = false;
        }
        SearchCriteriaChanged(Sources, new RoutedEventArgs());
    }
    private static string SelectedText(ComboBox combo)
    {
        return (combo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "";
    }
    private SearchRequest ReadSearchRequest()
    {
        return new SearchRequest(Query.Text, RegexMode.IsChecked == true, CaseMode.IsChecked == true, MultilineMode.IsChecked == true, (Sources.SelectedItem as SourceView)?.Id ?? "", Extension.Text.Trim(), PathFilter.Text.Trim(), settings.SearchResultLimit, SelectedText(Operator), SelectedText(SortMode), Paged: true);
    }
    private void SearchCriteriaChanged(object sender, RoutedEventArgs e)
    {
        if (refreshingSources || lastRequest == null || (ReadSearchRequest() with { Limit = lastRequest.Limit }) == lastRequest)
        {
            return;
        }
        ResetResultPages();
        ResultStatus.Text = "搜索条件已更改，请搜索以显示第一页。";
    }
    private void ResetResultPages()
    {
        searchCancellation?.Cancel();
        searchCancellation = null;
        resultPages.Clear();
        latestPage = null;
        lastRequest = null;
        resultPageIndex = 0;
        Results.ItemsSource = null;
        UpdateResultNavigation();
    }
    private async Task Search()
    {
        ResetResultPages();
        lastRequest = ReadSearchRequest();
        await LoadResultPage(lastRequest);
    }
    private async Task LoadResultPage(SearchRequest request)
    {
        using var cancellation = new CancellationTokenSource();
        searchCancellation = cancellation;
        UpdateResultNavigation();
        try
        {
            _ = new QueryPlan(request, settings.RegexTimeoutMilliseconds);
            ResultStatus.Text = "正在检索，可点击取消或按 Esc 停止…";
            var response = await client.Call<SearchResponse>("search", request, cancellation.Token);
            if (searchCancellation != cancellation)
            {
                return;
            }
            latestPage = response;
            if (response.Hits.Count > 0 || resultPages.Count == 0)
            {
                resultPages.Add(response.Hits);
                ShowResultPage(resultPages.Count - 1);
            }
            else
            {
                UpdateResultStatus();
            }
        }
        catch (OperationCanceledException)
        {
            if (searchCancellation == cancellation)
            {
                UpdateResultStatus();
                ResultStatus.Text += "\n本次检索已取消。";
            }
        }
        catch (Exception ex)
        {
            if (searchCancellation == cancellation)
            {
                UpdateResultStatus();
                ResultStatus.Text += "\n检索失败：" + ex.Message;
            }
        }
        finally
        {
            if (searchCancellation == cancellation)
            {
                searchCancellation = null;
                UpdateResultNavigation();
            }
        }
    }
    private void ShowResultPage(int index)
    {
        resultPageIndex = index;
        Results.ItemsSource = resultPages[index];
        if (resultPages[index].Count > 0)
        {
            Results.SelectedIndex = 0;
            Results.ScrollIntoView(Results.SelectedItem);
        }
        UpdateResultStatus();
        UpdateResultNavigation();
    }
    private void UpdateResultStatus()
    {
        if (latestPage is not { } page)
        {
            ResultStatus.Text = "";
            return;
        }
        var count = page.Total.HasValue ? $"共 {page.Total:N0} 条结果" : $"已找到至少 {page.Matched:N0} 条结果";
        ResultStatus.Text = $"{count} · 检查 {page.Examined:N0} 个候选 · 最近一次扫描 {page.PageElapsedMs:N0} 毫秒" + (page.Warning.Length > 0 ? "\n" + page.Warning : "") + (status?.Running == true || status?.Failed > 0 ? "\n索引仍在更新或存在问题文件，未处理内容不包含在结果中。" : "");
    }
    private void UpdateResultNavigation()
    {
        ResultPager.Visibility = resultPages.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultPageNumber.Text = $"第 {resultPageIndex + 1} 页";
        PreviousResultButton.IsEnabled = searchCancellation == null && resultPageIndex > 0;
        NextResultButton.IsEnabled = searchCancellation == null && (resultPageIndex + 1 < resultPages.Count || latestPage?.Next != null);
    }
    private void PreviousResults(object sender, RoutedEventArgs e)
    {
        if (searchCancellation == null && resultPageIndex > 0)
        {
            ShowResultPage(resultPageIndex - 1);
        }
    }
    private async void NextResults(object sender, RoutedEventArgs e)
    {
        if (searchCancellation != null)
        {
            return;
        }
        if (resultPageIndex + 1 < resultPages.Count)
        {
            ShowResultPage(resultPageIndex + 1);
        }
        else if (lastRequest is { } request && latestPage?.Next is { } next)
        {
            await LoadResultPage(request with { Cursor = next });
        }
    }
    private async void ResultSelected(object sender, SelectionChangedEventArgs e)
    {
        previewCancellation?.Cancel();
        highlightCancellation?.Cancel();
        renderVersion++;
        OriginalImage.Source = null;
        PreviewText.Document.Blocks.Clear();
        Segments.ItemsSource = null;
        preview = null;
        if (Results.SelectedItem is not Hit hit)
        {
            return;
        }
        using var cancellation = new CancellationTokenSource();
        previewCancellation = cancellation;
        try
        {
            var loaded = await client.Call<Preview>("preview", hit.Id, cancellation.Token);
            if (previewCancellation != cancellation)
            {
                return;
            }
            preview = loaded;
            PreviewTitle.Text = hit.Name;
            PreviewNote.Text = hit.Path + (hit.Member.Length > 0 ? "\n归档成员：" + hit.Member : "") + "\n状态：" + preview.State + (preview.Error.Length > 0 ? " · " + preview.Error : "");
            var info = new FileInfo(hit.Path);
            if (!info.Exists || info.LastWriteTimeUtc.Ticks != preview.Modified)
            {
                PreviewNote.Text += "\n源文件已变化或离线，这里显示上次提取的内容。";
            }
            Segments.ItemsSource = preview.Segments;
            Segments.SelectedItem = preview.Segments.FirstOrDefault(s => s.Location == hit.Location) ?? preview.Segments.FirstOrDefault();
            PageNumber.Text = Math.Max(1, preview.Segments.FindIndex(s => s.Location == hit.Location) + 1).ToString();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            PreviewNote.Text = ex.Message;
        }
        finally
        {
            if (previewCancellation == cancellation)
            {
                previewCancellation = null;
            }
        }
    }
    private async void SegmentSelected(object sender, SelectionChangedEventArgs e)
    {
        await RefreshSegment();
    }
    private async Task RefreshSegment()
    {
        highlightCancellation?.Cancel();
        highlightCancellation = null;
        if (Segments.SelectedItem is not Segment segment)
        {
            matchRanges.Clear();
            currentMatch = -1;
            PreviewText.Document.Blocks.Clear();
            return;
        }
        var limit = settings.PreviewTextChars;
        var length = Math.Min(limit, segment.Text.Length);
        if (length > 0 && length < segment.Text.Length && char.IsHighSurrogate(segment.Text[length - 1]))
        {
            length--;
        }
        var text = segment.Text[..length];
        var request = lastRequest;
        if (request?.Regex != true)
        {
            var ranges = request == null ? [] : new QueryPlan(request, settings.RegexTimeoutMilliseconds).Highlights(text);
            ShowPreviewText(text, ranges, segment.Text.Length, limit);
            return;
        }
        // 先显示正文，再按搜索设置计算高亮；切换片段时取消过时的等待任务。
        ShowPreviewText(text, [], segment.Text.Length, limit);
        using var cancellation = new CancellationTokenSource();
        highlightCancellation = cancellation;
        var timeout = settings.RegexTimeoutMilliseconds;
        try
        {
            await highlightGate.WaitAsync(cancellation.Token);
            try
            {
                var ranges = await Task.Run(() => new QueryPlan(request, timeout).Highlights(text, cancellation.Token), cancellation.Token);
                if (highlightCancellation == cancellation && !cancellation.IsCancellationRequested)
                {
                    ShowPreviewText(text, ranges, segment.Text.Length, limit);
                }
            }
            finally
            {
                highlightGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            // 正文已显示，本次不覆盖高亮。
        }
        finally
        {
            if (highlightCancellation == cancellation)
            {
                highlightCancellation = null;
            }
        }
    }
    private void ShowPreviewText(string text, List<(int Start, int Length)> highlights, int originalLength, int limit)
    {
        matchRanges.Clear();
        currentMatch = -1;
        PreviewText.Document.Blocks.Clear();
        var paragraph = new Paragraph { Margin = new Thickness(0), LineHeight = 23 };
        PreviewText.Document.Blocks.Add(paragraph);
        var offset = 0;
        foreach (var match in highlights)
        {
            if (match.Start < offset)
            {
                continue;
            }
            paragraph.Inlines.Add(new Run(text.Substring(offset, match.Start - offset)));
            var run = new Run(text.Substring(match.Start, match.Length)) { Background = new SolidColorBrush(Color.FromRgb(255, 211, 102)), Foreground = Brushes.Black };
            paragraph.Inlines.Add(run);
            matchRanges.Add(new TextRange(run.ContentStart, run.ContentEnd));
            offset = match.Start + match.Length;
        }
        paragraph.Inlines.Add(new Run(text[offset..]));
        if (originalLength > text.Length)
        {
            paragraph.Inlines.Add(new Run($"\n\n当前片段的预览上限为 {limit:N0} 个 UTF-16 代码单元。检索仍使用完整已收录正文。") { Foreground = Brushes.Orange });
        }
        MoveMatch(1);
    }
    private void MoveMatch(int direction)
    {
        if (matchRanges.Count == 0)
        {
            MatchStatus.Text = "当前片段无可高亮命中";
            return;
        }
        currentMatch = (currentMatch + direction + matchRanges.Count) % matchRanges.Count;
        var range = matchRanges[currentMatch];
        PreviewText.Selection.Select(range.Start, range.End);
        (range.Start.Parent as FrameworkContentElement)?.BringIntoView();
        MatchStatus.Text = $"{currentMatch + 1} / {matchRanges.Count}";
    }
    private async void AddSource(object sender, RoutedEventArgs e)
    {
        var dialog = new FolderPicker(this);
        if (dialog.ShowDialog() != true)
        {
            return;
        }
        var path = Path.GetFullPath(dialog.SelectedPath).TrimEnd('\\');
        if (path.EndsWith(':'))
        {
            path += "\\";
        }
        if (settings.Sources.Any(s => path.Equals(s.Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) || (path + "\\").StartsWith(s.Path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) || (s.Path.TrimEnd('\\') + "\\").StartsWith(path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
        {
            ThemedMessage.Show(this, "该目录与已有索引源重叠，请在已有目录的规则中调整范围。", "搜索目录");
            return;
        }
        var updated = settings with { Sources = [.. settings.Sources, new(Guid.NewGuid().ToString("N"), path)] };
        await SaveSettings(updated);
    }
    private async Task SaveSettings(Settings updated)
    {
        try
        {
            await client.Call<bool>("save", updated);
            var previous = settings;
            settings = updated;
            ApplyTheme();
            RefreshSources();
            if (latestPage?.Next != null && (previous.SearchBudgetSeconds != updated.SearchBudgetSeconds || previous.SearchResultCeiling != updated.SearchResultCeiling || previous.RegexTimeoutMilliseconds != updated.RegexTimeoutMilliseconds))
            {
                latestPage = latestPage with { Next = null, Total = null, Limited = true, Warning = "搜索设置已变更，请重新搜索后继续翻页。" };
                UpdateResultStatus();
                UpdateResultNavigation();
            }
            if ((previous.PreviewTextChars != updated.PreviewTextChars || previous.RegexTimeoutMilliseconds != updated.RegexTimeoutMilliseconds) && Segments.SelectedItem != null)
            {
                await RefreshSegment();
            }
        }
        catch (Exception ex)
        {
            ThemedMessage.Show(this, ex.Message, "保存失败");
        }
    }
    private async void EditRules(object sender, RoutedEventArgs e)
    {
        var id = (Sources.SelectedItem as SourceView)?.Id;
        var source = settings.Sources.FirstOrDefault(s => s.Id == id);
        if (source == null)
        {
            ThemedMessage.Show(this, "请先选中一个具体目录。", "目录规则");
            return;
        }
        var input = new TextBox { Text = source.Excludes.Replace(";", "\r\n"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 90, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var enabled = new CheckBox { Content = "启用此目录", IsChecked = source.Enabled };
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = "排除项用分号分隔；支持目录名、*.扩展名、相对或绝对路径。", TextWrapping = TextWrapping.Wrap });
        body.Children.Add(input);
        body.Children.Add(enabled);
        var inherit = new CheckBox { Content = "继承全局默认索引格式", IsChecked = source.Extensions == null };
        var formats = new FormatSelector(source.Extensions ?? settings.Extensions) { IsEnabled = source.Extensions != null };
        inherit.Click += (_, _) => formats.IsEnabled = inherit.IsChecked != true;
        body.Children.Add(inherit);
        body.Children.Add(formats);
        if (Dialog("目录规则与索引格式", body, 850, 760))
        {
            await SaveSettings(settings with { Sources = settings.Sources.Select(s => s.Id == source.Id ? s with { Excludes = input.Text.ReplaceLineEndings(";"), Enabled = enabled.IsChecked == true, Extensions = inherit.IsChecked == true ? null : formats.Selection } : s).ToList() });
        }
    }
    private async void RemoveSource(object sender, RoutedEventArgs e)
    {
        var id = (Sources.SelectedItem as SourceView)?.Id;
        if (settings.Sources.Any(s => s.Id == id) && ThemedMessage.Show(this, "停止索引并移除此目录？\n\n将停止该目录的索引任务，并移除它在本程序中的索引记录。磁盘上的文件和文件夹会保留。", "移除搜索目录", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
        {
            await SaveSettings(settings with { Sources = settings.Sources.Where(s => s.Id != id).ToList() });
        }
    }
    private async void OpenSettings(object sender, RoutedEventArgs e)
    {
        var body = new StackPanel();
        var palette = new Button { Content = "打开超级调色盘", HorizontalAlignment = HorizontalAlignment.Left };
        palette.Click += (_, _) => new PaletteWindow(this).ShowDialog();
        body.Children.Add(palette);
        var formatsButton = new Button { Content = "选择默认索引格式", HorizontalAlignment = HorizontalAlignment.Left };
        formatsButton.Click += async (_, _) =>
        {
            var selector = new FormatSelector(settings.Extensions);
            if (Dialog("默认索引格式 · 修改后自动核对范围", selector, 850, 760)) await SaveSettings(settings with { Extensions = selector.Selection });
        };
        body.Children.Add(formatsButton);
        var fields = new Dictionary<string, TextBox>();
        void Field(string key, string label, object value, Panel? target = null)
        {
            target ??= body;
            target.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 9, 0, 0) });
            var input = new TextBox { Text = value.ToString() };
            System.Windows.Automation.AutomationProperties.SetName(input, label);
            fields.Add(key, input);
            target.Children.Add(input);
        }
        StackPanel Group(string title)
        {
            var panel = new StackPanel { Margin = new Thickness(18, 0, 0, 7) };
            var group = new Expander { Header = title, Content = panel, Margin = new Thickness(4, 10, 4, 0) };
            group.SetResourceReference(ForegroundProperty, "TextBrush");
            body.Children.Add(group);
            return panel;
        }
        Field("workers", "并行提取文件数（1～8，图片识别单独限流）", settings.ExtractConcurrency);
        Field("file", "单文件大小限制（MiB，二进制兆字节）", settings.MaxFileBytes / 1024 / 1024);
        Field("expanded", "单个归档累计解压限制（MiB）", settings.MaxExpandedBytes / 1024 / 1024);
        Field("depth", "归档最大嵌套深度", settings.MaxArchiveDepth);
        Field("text", "单个外层文件文字上限（每单位 1,048,576 个 UTF-16 代码单元）", settings.MaxTextChars / 1024 / 1024);
        Field("timeout", "单文件提取超时（秒）", settings.ExtractTimeoutSeconds);
        Field("memory", "提取进程私有内存上限（MiB）", settings.WorkerMemoryBytes / 1024 / 1024);
        body.Children.Add(new TextBlock { Text = "识别语言：中文与英文；模型随程序提供，可离线使用。", Margin = new Thickness(4, 12, 4, 4), TextWrapping = TextWrapping.Wrap });
        var ocr = new CheckBox { Content = "启用图片与扫描 PDF 的离线文字识别", IsChecked = settings.Ocr };
        body.Children.Add(ocr);
        var parsing = Group("高级解析与识别");
        Field("archiveDocuments", "单个归档累计文档记录上限（不含已排除成员）", settings.MaxArchiveDocuments, parsing);
        Field("xmlChars", "单个结构化 XML 文字上限（字符）", settings.MaxStructuredXmlChars, parsing);
        Field("imagePixels", "单张图片识别像素上限", settings.MaxOcrImagePixels, parsing);
        Field("pdfWidth", "PDF 渲染最大宽度（像素，影响预览和扫描页识别）", settings.PdfRenderWidth, parsing);
        Field("htmlTimeout", "网页清理每步超时（秒）", settings.HtmlCleanupTimeoutSeconds, parsing);
        Field("ocrConcurrency", "识别相关任务并行数（1～8，受并行提取数限制）", settings.OcrConcurrency, parsing);
        Field("ocrThreads", "每个识别任务的计算线程数（1～8）", settings.OcrThreads, parsing);
        parsing.Children.Add(new TextBlock { Text = "Windows 内容过滤器继承全局文字上限。修改高级解析限额后，可在问题文件中重试受影响的文件。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 8, 4, 0) });
        var searching = Group("高级搜索");
        Field("regexTimeout", "单文档正则搜索超时（毫秒）", settings.RegexTimeoutMilliseconds, searching);
        Field("searchBudget", "每页搜索时间上限（秒）", settings.SearchBudgetSeconds, searching);
        Field("searchLimit", "搜索结果每页条数", settings.SearchResultLimit, searching);
        Field("searchCeiling", "整次搜索的结果总上限（1～5000）", settings.SearchResultCeiling, searching);
        searching.Children.Add(new TextBlock { Text = "查询最多 8192 个字符。单文档的索引词项超过 10 万时，改为精确扫描该文档。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 8, 4, 0) });
        var display = Group("高级预览");
        Field("previewText", "每个文字片段的预览上限（UTF-16 代码单元）", settings.PreviewTextChars, display);
        display.Children.Add(new TextBlock { Text = "预览正则高亮跟随高级搜索中的单文档正则超时。保存后立即刷新当前片段。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 8, 4, 0) });
        body.Children.Add(new TextBlock { Text = "索引位置：" + profile.Root, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 12, 4, 0) });
        if (!Dialog("索引与资源设置", body, 590, 760))
        {
            return;
        }
        try
        {
            await SaveSettings(settings with
            {
                ExtractConcurrency = int.Parse(fields["workers"].Text),
                MaxFileBytes = checked(long.Parse(fields["file"].Text) * 1024 * 1024),
                MaxExpandedBytes = checked(long.Parse(fields["expanded"].Text) * 1024 * 1024),
                MaxArchiveDepth = int.Parse(fields["depth"].Text),
                MaxTextChars = checked(int.Parse(fields["text"].Text) * 1024 * 1024),
                ExtractTimeoutSeconds = int.Parse(fields["timeout"].Text),
                WorkerMemoryBytes = checked(long.Parse(fields["memory"].Text) * 1024 * 1024),
                Ocr = ocr.IsChecked == true,
                OcrLanguages = "chi_sim+eng",
                MaxArchiveDocuments = int.Parse(fields["archiveDocuments"].Text),
                MaxStructuredXmlChars = long.Parse(fields["xmlChars"].Text),
                MaxOcrImagePixels = int.Parse(fields["imagePixels"].Text),
                PdfRenderWidth = int.Parse(fields["pdfWidth"].Text),
                HtmlCleanupTimeoutSeconds = int.Parse(fields["htmlTimeout"].Text),
                OcrConcurrency = int.Parse(fields["ocrConcurrency"].Text),
                OcrThreads = int.Parse(fields["ocrThreads"].Text),
                RegexTimeoutMilliseconds = int.Parse(fields["regexTimeout"].Text),
                SearchBudgetSeconds = int.Parse(fields["searchBudget"].Text),
                SearchResultLimit = int.Parse(fields["searchLimit"].Text),
                SearchResultCeiling = int.Parse(fields["searchCeiling"].Text),
                PreviewTextChars = int.Parse(fields["previewText"].Text)
            });
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            ThemedMessage.Show(this, "请输入有效的整数。", "设置");
        }
    }
    private async void ArchivePasswordDialog(object sender, RoutedEventArgs e)
    {
        var path = new TextBox { Text = (Results.SelectedItem as Hit)?.Path ?? "" };
        var password = new PasswordBox { Margin = new Thickness(3), Padding = new Thickness(10, 7, 10, 7) };
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = "外层归档或 PDF 的完整路径" });
        body.Children.Add(path);
        body.Children.Add(new TextBlock { Text = "密码使用 Windows 当前用户保护机制加密保存，不写入普通设置文件。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) });
        body.Children.Add(password);
        if (Dialog("归档与 PDF 密码", body, 620, 330))
        {
            try
            {
                var queued = await client.Call<bool>("password", new ArchivePassword(path.Text.Trim(), password.Password));
                IndexState.Text = queued ? "密码已加密保存，仅重新提取此文件。" : "密码已保存，无需重新排队。";
            }
            catch (Exception ex)
            {
                ThemedMessage.Show(this, ex.Message, "保存密码失败");
            }
        }
    }
    private bool Dialog(string title, FrameworkElement body, double width = 590, double height = 300)
    {
        var dialog = new ThemedWindow { Owner = this, Title = title, Width = width, Height = height, MinWidth = 400, MinHeight = 250, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (Brush)FindResource("BackgroundBrush"), Foreground = (Brush)FindResource("TextBrush") };
        dialog.SetResourceReference(BackgroundProperty, "BackgroundBrush");
        dialog.SetResourceReference(ForegroundProperty, "TextBrush");
        var panel = new DockPanel { Margin = new Thickness(18) };
        var save = new Button { Content = "保存", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 90, Margin = new Thickness(0, 12, 0, 0) };
        save.Click += (_, _) => dialog.DialogResult = true;
        DockPanel.SetDock(save, Dock.Bottom);
        panel.Children.Add(save);
        panel.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Content = panel;
        return dialog.ShowDialog() == true;
    }
    private void ShowIndexTasks(object sender, RoutedEventArgs e)
    {
        new IndexRecordsWindow(this, client, issues: false, () => status).ShowDialog();
    }
    private void ShowIssues(object sender, RoutedEventArgs e)
    {
        new IndexRecordsWindow(this, client, issues: true, () => status).ShowDialog();
    }
    private async void RenderPage(object sender, RoutedEventArgs e)
    {
        if (preview == null || preview.Member.Length > 0)
        {
            PreviewNote.Text += "\n归档成员可查看文字预览，原版式请打开外层归档。";
            return;
        }
        var selected = preview;
        var version = ++renderVersion;
        try
        {
            var bytes = await File.ReadAllBytesAsync(selected.Path);
            var page = int.TryParse(PageNumber.Text, out var parsed) ? Math.Max(1, parsed) : 1;
            var image = Extractor.Extension(selected.Path) == "pdf" ? await PdfRenderer.Render(bytes, page - 1, settings.PdfRenderWidth) : bytes;
            if (version != renderVersion || preview != selected)
            {
                return;
            }
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = new MemoryStream(image);
            bitmap.EndInit();
            bitmap.Freeze();
            OriginalImage.Source = bitmap;
        }
        catch (Exception ex)
        {
            PreviewNote.Text = "原页预览失败：" + ex.Message;
        }
    }
    private void OpenSelected(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is Hit hit)
        {
            Shell(hit.Path);
        }
    }
    private void OpenFolder(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is Hit hit)
        {
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            start.Arguments = "/select,\"" + hit.Path + "\"";
            Process.Start(start);
        }
    }
    private static void Shell(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ThemedMessage.Show(ex.Message, "打开文件失败");
        }
    }
    private void CopyPath(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is Hit hit)
        {
            Clipboard.SetText(hit.Path + (hit.Member.Length > 0 ? " ! " + hit.Member : ""));
        }
    }
    private void ExportResults(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "逗号分隔文本 (*.csv)|*.csv", FileName = "AnytxtPlus-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv" };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }
        static string Cell(string value)
        {
            var sanitized = value.Length > 0 && "=+-@\t\r".Contains(value[0]) ? "'" + value : value;
            return "\"" + sanitized.Replace("\"", "\"\"") + "\"";
        }
        var scope = latestPage?.Total.HasValue == true ? "完整" : "部分，仅包含已加载结果";
        var loaded = resultPages.SelectMany(page => page).ToList();
        var text = "文件名,路径,归档成员,格式,位置,命中上下文,结果范围\r\n" + string.Join("\r\n", loaded.Select(h => string.Join(',', new[] { h.Name, h.Path, h.Member, h.Format, h.Location, h.Snippet, scope }.Select(Cell))));
        File.WriteAllText(dialog.FileName, text, new UTF8Encoding(false));
        ResultStatus.Text += $"\n已导出 {loaded.Count:N0} 条（{scope}）。";
    }
    private void ToggleTheme(object sender, RoutedEventArgs e)
    {
        var open = OwnedWindows.OfType<PaletteWindow>().FirstOrDefault();
        if (open != null) open.Activate();
        else new PaletteWindow(this).ShowDialog();
    }
    internal void PreviewPalette(Settings updated)
    {
        settings = updated;
        ApplyTheme();
    }
    internal void PersistAppearance()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var snapshot = settings;
        Task.Run(() => client.Call<bool>("save", snapshot, timeout.Token)).GetAwaiter().GetResult();
    }
    internal void ChooseTheme(string name)
    {
        var previous = settings;
        PreviewPalette(settings with { Theme = name });
        try { PersistAppearance(); }
        catch { PreviewPalette(previous); throw; }
    }
    internal void LogAppearance(Exception error, string action)
    {
        IndexState.Text = action + "：" + error.Message;
    }
    internal Settings Appearance => settings;
    internal async Task SetAppearance(string name, string color, double opacity)
    {
        await SaveSettings(settings with { Theme = name, CustomColor = color, BackgroundOpacity = opacity });
    }
    internal void PreviewBackgroundOpacity(double value)
    {
        if (Application.Current.Resources["BackgroundBrush"] is Brush brush)
        {
            var preview = brush.CloneCurrentValue();
            preview.Opacity = Math.Clamp(value, .65, 1);
            Application.Current.Resources["BackgroundBrush"] = preview;
        }
    }
    private void ApplyTheme()
    {
        Themes.Apply(settings);
    }
    private void Restore()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        Query.Focus();
    }
    private async void ScanNow(object sender, RoutedEventArgs e)
    {
        try
        {
            await client.Call<bool>("scan");
            await Poll();
        }
        catch (Exception ex)
        {
            IndexState.Text = ex.Message;
        }
    }
    private async void PauseIndex(object sender, RoutedEventArgs e)
    {
        try
        {
            await client.Call<bool>("pause", status?.Paused != true);
            await Poll();
        }
        catch (Exception ex)
        {
            IndexState.Text = ex.Message;
        }
    }
    private void SourceSelected(object sender, SelectionChangedEventArgs e)
    {
        SearchCriteriaChanged(sender, e);
    }
    private async void SearchClick(object sender, RoutedEventArgs e)
    {
        await Search();
    }
    private async void QueryKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            await Search();
        }
    }
    private void CancelSearch(object sender, RoutedEventArgs e)
    {
        searchCancellation?.Cancel();
    }
    private void PreviousMatch(object sender, RoutedEventArgs e)
    {
        MoveMatch(-1);
    }
    private void NextMatch(object sender, RoutedEventArgs e)
    {
        MoveMatch(1);
    }
    private void PreviousPage(object sender, RoutedEventArgs e)
    {
        PageNumber.Text = Math.Max(1, (int.TryParse(PageNumber.Text, out var page) ? page : 1) - 1).ToString();
        RenderPage(sender, e);
    }
    private void NextPage(object sender, RoutedEventArgs e)
    {
        PageNumber.Text = ((int.TryParse(PageNumber.Text, out var page) ? page : 1) + 1).ToString();
        RenderPage(sender, e);
    }
    private void DragWindow(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }
        for (var item = e.OriginalSource as DependencyObject; item != null; item = VisualTreeHelper.GetParent(item))
        {
            if (item is System.Windows.Controls.Primitives.ButtonBase)
            {
                return;
            }
            if (item == sender)
            {
                break;
            }
        }
        if (e.ClickCount == 2)
        {
            Maximize(sender, e);
            return;
        }
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }
        if (WindowState == WindowState.Maximized)
        {
            var pointer = PointToScreen(e.GetPosition(this));
            var ratio = e.GetPosition(this).X / ActualWidth;
            WindowState = WindowState.Normal;
            var point = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice.Transform(pointer) ?? pointer;
            Left = point.X - ActualWidth * ratio;
            Top = point.Y - 24;
        }
        DragMove();
        e.Handled = true;
    }
    private void Minimize(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }
    private void Maximize(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }
    private void CloseWindow(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
