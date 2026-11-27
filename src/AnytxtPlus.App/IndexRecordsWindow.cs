using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using AnytxtPlus.Core;

namespace AnytxtPlus.App;

internal sealed class IndexRecordsWindow : ThemedWindow
{
    private readonly PipeClient client;
    private readonly bool issues;
    private readonly Func<IndexStatus?> status;
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<long> cursors = [0];
    private readonly ListBox list = new();
    private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 0, 4, 8) };
    private readonly TextBlock position = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4) };
    private readonly CheckBox viewed = new() { Content = "显示已查看", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
    private readonly Button previous = new() { Content = "上一页" };
    private readonly Button next = new() { Content = "下一页" };
    private readonly Button refresh = new() { Content = "刷新" };
    private readonly Button retry = new() { Content = "重试选中" };
    private readonly Button retryAll = new() { Content = "全部重试", ToolTip = "重试当前筛选范围内所有页的问题文件" };
    private readonly Button clear = new();
    private IndexPage page = new([], 0, false);
    private bool busy;
    private readonly TextBox search = new() { ToolTip = "输入文件名、路径、问题状态或错误详情" };
    private readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private bool filterPending;
    private long filterVersion;
    private string Keyword => search.Text.Trim();

    internal IndexRecordsWindow(Window owner, PipeClient client, bool issues, Func<IndexStatus?> status)
    {
        Owner = owner;
        this.client = client;
        this.issues = issues;
        this.status = status;
        Title = issues ? "问题文件" : "索引任务与文件";
        Width = 960;
        Height = 650;
        MinWidth = 680;
        MinHeight = 420;
        clear.Content = issues ? "清空问题列表" : "清空最近完成";
        var panel = new DockPanel { Margin = new Thickness(20, 4, 20, 16) };
        DockPanel.SetDock(summary, Dock.Top);
        panel.Children.Add(summary);
        var label = new TextBlock { Text = issues ? "问题记录" : "最近完成的文件", FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 0, 4, 6) };
        DockPanel.SetDock(label, Dock.Top);
        panel.Children.Add(label);
        if (issues)
        {
            var bar = new DockPanel { Margin = new Thickness(4, 0, 4, 6) };
            var caption = new Label { Content = "搜索问题", Target = search, VerticalContentAlignment = VerticalAlignment.Center };
            var reset = new Button { Content = "清除搜索", Margin = new Thickness(6, 0, 0, 0) };
            reset.Click += (_, _) => { search.Clear(); search.Focus(); ScheduleFilter(true); };
            DockPanel.SetDock(reset, Dock.Right);
            bar.Children.Add(reset);
            bar.Children.Add(caption);
            bar.Children.Add(search);
            DockPanel.SetDock(bar, Dock.Top);
            panel.Children.Add(bar);
            search.TextChanged += (_, _) => ScheduleFilter(false);
            search.KeyDown += (_, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter)
                {
                    e.Handled = true;
                    ScheduleFilter(true);
                }
            };
            searchTimer.Tick += async (_, _) => await ApplyFilter();
        }
        var footer = new StackPanel();
        var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        buttons.Children.Add(previous);
        buttons.Children.Add(next);
        buttons.Children.Add(position);
        buttons.Children.Add(refresh);
        if (issues)
        {
            buttons.Children.Add(viewed);
            buttons.Children.Add(retry);
            buttons.Children.Add(retryAll);
        }
        buttons.Children.Add(clear);
        footer.Children.Add(buttons);
        footer.Children.Add(feedback);
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(footer);
        list.SelectionMode = issues ? SelectionMode.Extended : SelectionMode.Single;
        list.ItemTemplate = RecordTemplate();
        list.SetResourceReference(Control.BackgroundProperty, "InputBrush");
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(list, true);
        System.Windows.Automation.AutomationProperties.SetName(list, issues ? "问题文件列表" : "最近完成的文件");
        list.SelectionChanged += (_, _) => UpdateButtons();
        panel.Children.Add(list);
        Content = panel;

        previous.Click += async (_, _) => await Run(async () =>
        {
            await Load(cursors[^2]);
            cursors.RemoveAt(cursors.Count - 1);
        });
        next.Click += async (_, _) => await Run(async () =>
        {
            var before = page.Items[^1].Id;
            await Load(before);
            cursors.Add(before);
        });
        refresh.Click += async (_, _) => await Run(() => Load(cursors[^1]));
        viewed.Click += (_, _) => ScheduleFilter(true);
        retry.Click += async (_, _) => await Run(async () =>
        {
            var selection = list.SelectedItems.Cast<RecordRow>().Select(row => new IssueKey(row.Record.Source, row.Record.Path, row.Record.Id)).ToList();
            var count = await client.Call<int>("retryIssues", selection, lifetime.Token);
            await Load(cursors[^1]);
            feedback.Text = count == 0 ? "所选记录已更新，请刷新后再试。" : $"已提交 {count:N0} 个文件重试。";
        });
        retryAll.Click += async (_, _) => await Run(async () =>
        {
            feedback.Text = "正在提交当前筛选范围内的问题文件…";
            var result = await client.Call<RetryAllIssuesResult>(Keyword.Length == 0 ? "retryAllIssues" : "retryMatchingIssues", new RetryAllIssuesRequest(viewed.IsChecked == true, Keyword), lifetime.Token);
            await Load(cursors[^1]);
            feedback.Text = $"已排队 {result.Queued:N0} 个文件，跳过 {result.Skipped:N0} 个。";
        });
        clear.Click += async (_, _) => await Run(async () =>
        {
            if (issues && Keyword.Length > 0) return;
            var text = issues ? "将现有问题标为已查看。可通过“显示已查看”再次查看，源文件、索引和已安排的重试都会保留。" : "清空最近完成记录。源文件、索引和索引任务都会保留，之后完成的任务会继续显示。";
            if (ThemedMessage.Show(this, text, Title, MessageBoxButton.YesNo, acceptText: "确认清空") != MessageBoxResult.Yes)
                return;
            await client.Call<bool>(issues ? "clearIssues" : "clearHistory", token: lifetime.Token);
            await LoadFirst();
            feedback.Text = issues ? "现有问题已标为已查看。" : "最近完成记录已清空。";
        });

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += async (_, _) =>
        {
            UpdateSummary();
            if (!filterPending && cursors.Count == 1 && list.SelectedItems.Count == 0)
                await Run(() => Load(0), automatic: true);
        };
        Loaded += async (_, _) =>
        {
            UpdateSummary();
            timer.Start();
            await Run(LoadFirst);
        };
        Closed += (_, _) => { timer.Stop(); searchTimer.Stop(); lifetime.Cancel(); lifetime.Dispose(); };
        UpdateButtons();
    }

    private async void ScheduleFilter(bool immediate)
    {
        filterVersion++;
        filterPending = true;
        list.UnselectAll();
        list.ItemsSource = null;
        page = new([], 0, false);
        feedback.Text = "";
        UpdateButtons();
        searchTimer.Stop();
        searchTimer.Start();
        if (immediate)
        {
            await ApplyFilter();
        }
    }

    private async Task ApplyFilter()
    {
        if (busy) return;
        searchTimer.Stop();
        filterPending = false;
        await Run(LoadFirst);
    }

    private async Task LoadFirst()
    {
        await Load(0);
        cursors.Clear();
        cursors.Add(0);
    }

    private async Task Load(long before)
    {
        var version = filterVersion;
        var method = !issues ? "history" : Keyword.Length == 0 ? "issues" : "matchingIssues";
        var loaded = await client.Call<IndexPage>(method, new IndexPageRequest(before, viewed.IsChecked == true, Keyword), lifetime.Token);
        lifetime.Token.ThrowIfCancellationRequested();
        if (filterPending || version != filterVersion) return;
        if (!loaded.Items.SequenceEqual(page.Items))
            list.ItemsSource = loaded.Items.Select(item => new RecordRow(item, issues)).ToList();
        page = loaded;
    }

    private async Task Run(Func<Task> operation, bool automatic = false)
    {
        if (busy)
            return;
        busy = true;
        if (!automatic)
            feedback.Text = "";
        UpdateButtons();
        try
        {
            await operation();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!lifetime.IsCancellationRequested)
                feedback.Text = "读取或更新记录失败：" + ex.Message;
        }
        finally
        {
            busy = false;
            UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        var ready = !busy && !filterPending;
        previous.IsEnabled = ready && cursors.Count > 1;
        next.IsEnabled = ready && page.More;
        refresh.IsEnabled = ready;
        clear.IsEnabled = ready && Keyword.Length == 0;
        clear.ToolTip = Keyword.Length == 0 ? null : "清除搜索后可清空整个问题列表";
        ToolTipService.SetShowOnDisabled(clear, true);
        retryAll.Content = Keyword.Length == 0 ? "全部重试" : "重试全部匹配";
        retry.IsEnabled = ready && list.SelectedItems.Count > 0;
        retryAll.IsEnabled = ready && page.Total > 0;
        position.Text = $"第 {cursors.Count:N0} 页 · 共 {page.Total:N0} 条";
        if (page.Items.Count == 0 && page.Total == 0)
            position.Text = issues ? (Keyword.Length == 0 ? "当前没有问题文件" : "当前范围内没有匹配的问题文件") : "暂无最近完成记录";
        if (filterPending) position.Text = "正在筛选…";
    }

    private void UpdateSummary()
    {
        if (issues)
        {
            summary.Text = "可多选文件后重试。清空会把现有问题标为已查看。";
            return;
        }
        var current = status();
        if (current == null)
            return;
        summary.Text = $"本次启动已处理 {current.Processed:N0} · 待处理 {current.Pending:N0} · 已发现 {current.Discovered:N0} · 主文件表核对 {current.Baselines:N0} 次\n{current.Message}";
        var workers = string.Join("\n", (current.Workers ?? []).Select(worker => $"[{worker.Worker}] {worker.Stage} · {worker.Path}"));
        var monitors = string.Join("\n", (current.Monitors ?? []).Select(monitor => $"{monitor.State} · {monitor.Root} · {monitor.Message}"));
        summary.Text += "\n正在处理：" + (workers.Length == 0 ? "无" : "\n" + workers) + "\n监控目录：" + (monitors.Length == 0 ? "无" : "\n" + monitors);
        summary.MaxHeight = 155;
        summary.ToolTip = summary.Text;
    }

    private static DataTemplate RecordTemplate()
    {
        var row = new FrameworkElementFactory(typeof(DockPanel));
        var icon = new FrameworkElementFactory(typeof(IndexIcon));
        row.AppendChild(icon);
        var text = new FrameworkElementFactory(typeof(StackPanel));
        foreach (var property in new[] { nameof(RecordRow.Headline), nameof(RecordRow.Path), nameof(RecordRow.Detail) })
        {
            var line = new FrameworkElementFactory(typeof(TextBlock), property);
            line.SetBinding(TextBlock.TextProperty, new Binding(property));
            line.SetBinding(ToolTipProperty, new Binding(property));
            line.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            text.AppendChild(line);
        }
        row.AppendChild(text);
        var template = new DataTemplate { VisualTree = row };
        var emptyDetail = new DataTrigger { Binding = new Binding(nameof(RecordRow.Detail)), Value = "" };
        emptyDetail.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed, nameof(RecordRow.Detail)));
        template.Triggers.Add(emptyDetail);
        return template;
    }

    private sealed record RecordRow(IndexRecord Record, bool Issue)
    {
        public string Path => Record.Path;
        public string Headline => Record.State + (Record.Viewed ? " · 已查看" : "") + (Record.At == 0 ? "" : " · " + DateTimeOffset.FromUnixTimeMilliseconds(Record.At).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"));
        public string Detail => !Issue ? Record.Error : (Record.Queued ? (Record.RetryAt > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() ? "预计重试 " + DateTimeOffset.FromUnixTimeMilliseconds(Record.RetryAt).LocalDateTime.ToString("MM-dd HH:mm:ss") : "已排队或正在处理") : Record.State switch
        {
            "需密码" when Record.Error.Contains("为知笔记加密文档", StringComparison.Ordinal) => "在为知笔记客户端解密后重试",
            "需密码" => "提供归档密码后重试",
            "受限" or "部分索引" => "检查索引限额后重试",
            "不支持" => "检查文件格式或解析组件",
            "跳过" => "检查索引设置后重试",
            _ => "等待手动重试"
        }) + " · " + Record.Error;
    }
}
