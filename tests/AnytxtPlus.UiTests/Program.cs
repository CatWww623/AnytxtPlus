using Size = System.Windows.Size;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ListBox = System.Windows.Controls.ListBox;
using SelectionMode = System.Windows.Controls.SelectionMode;
using TreeView = System.Windows.Controls.TreeView;
using TextBox = System.Windows.Controls.TextBox;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AnytxtPlus.App;
using AnytxtPlus.Core;
using Microsoft.Data.Sqlite;

internal static class Program
{
    private static int passed;
    private static void Check(bool condition, string name)
    {
        if (!condition)
            throw new InvalidOperationException(name);
        passed++;
        Console.WriteLine("通过：" + name);
    }
    private static void Pump(int milliseconds = 80)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
    private static void Render(FrameworkElement control, string path, int width, int height)
    {
        control.Measure(new Size(width, height));
        control.Arrange(new Rect(0, 0, width, height));
        control.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(control);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = System.IO.File.Create(path);
        encoder.Save(file);
        Check(file.Length > 2000, "渲染：" + System.IO.Path.GetFileName(path));
    }
    private static void ConfirmClear(Window owner, Button clear)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var dialog = System.Windows.Application.Current.Windows.OfType<ThemedWindow>().Single(window => window.Owner == owner);
            var buttons = ((DockPanel)dialog.Content!).Children.OfType<StackPanel>().Single();
            buttons.Children.OfType<Button>().Single(button => (string)button.Content == "确认清空").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        timer.Start();
        clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(350);
    }
    private static void CheckMaximizeOnScreens(MainWindow main)
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(main).Handle;
        var maximize = (Button)((System.Windows.Shapes.Path)main.FindName("MaximizeGlyph")).Parent;
        var footer = (TextBlock)main.FindName("CurrentFile");
        var content = (FrameworkElement)main.Content;
        var element = System.Windows.Automation.AutomationElement.FromHandle(handle);
        var title = (Grid)main.FindName("TitleBar");
        void DoubleClickTitle()
        {
            var click = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent };
            typeof(System.Windows.Input.MouseButtonEventArgs).GetProperty("ClickCount")!.SetValue(click, 2);
            title.RaiseEvent(click);
            Pump();
        }
        void ClickMaximize()
        {
            maximize.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
        }
        var screens = System.Windows.Forms.Screen.AllScreens.OrderByDescending(screen => screen.Primary).ToList();
        if (screens.Count > 1)
        {
            screens.Add(screens[0]);
        }
        foreach (var screen in screens)
        {
            var work = screen.WorkingArea;
            var width = Math.Min(1480, work.Width);
            var height = Math.Min(900, work.Height);
            Check(Native.SetWindowPos(handle, IntPtr.Zero, work.Left + (work.Width - width) / 2, work.Top + (work.Height - height) / 2, width, height, 0x14), "移动测试窗口到 " + screen.DeviceName);
            Pump();
            var normal = element.Current.BoundingRectangle;
            Check(System.Windows.Forms.Screen.FromHandle(handle).DeviceName == screen.DeviceName, "窗口已进入目标屏 " + screen.DeviceName);
            foreach (var (name, toggle) in new (string, Action)[] { ("最大化按钮", ClickMaximize), ("双击标题栏", DoubleClickTitle) })
            {
                toggle();
                var bounds = element.Current.BoundingRectangle;
                var expected = new Rect(work.Left, work.Top, work.Width, work.Height);
                var bottomRight = content.PointToScreen(new System.Windows.Point(content.ActualWidth, content.ActualHeight));
                var footerBottom = footer.PointToScreen(new System.Windows.Point(0, footer.ActualHeight)).Y;
                Check(main.WindowState == WindowState.Maximized && bounds == expected, $"{screen.DeviceName} {name} 应覆盖 {expected}，实际 {bounds}");
                Check(Math.Abs(bottomRight.Y - work.Bottom) <= 1 && footerBottom > work.Top && footerBottom <= work.Bottom, "底部索引状态位于目标屏工作区内");
                toggle();
                Check(main.WindowState == WindowState.Normal && element.Current.BoundingRectangle == normal, $"{name} 还原到 {normal}，实际 {element.Current.BoundingRectangle}");
            }
        }
    }
    [STAThread]
    public static int Main(string[] args)
    {
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        var index = Array.IndexOf(args, "--profile");
        var profile = new Profile(args[index + 1]);
        var output = System.IO.Path.GetDirectoryName(profile.Root)!;
        profile.Save(new Settings { ExclusionsVersion = 1 });
        var hostPath = System.IO.Path.Combine(Environment.CurrentDirectory, "src/AnytxtPlus.Host/bin/Debug/net10.0-windows10.0.19041.0/AnytxtPlus.Host.exe");
        var hostIndex = Array.IndexOf(args, "--host");
        if (hostIndex >= 0) hostPath = System.IO.Path.GetFullPath(args[hostIndex + 1]);
        var start = new ProcessStartInfo(hostPath) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--profile");
        start.ArgumentList.Add(profile.Root);
        using var host = Process.Start(start)!;
        var client = new PipeClient(profile);
        var app = new App();
        app.InitializeComponent();
        Themes.Apply(new Settings());
        MainWindow? main = null;
        try
        {
            Task.Run(() => client.Call<Settings>("settings")).GetAwaiter().GetResult();
            main = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000 };
            main.Show();
            Pump(300);
            CheckMaximizeOnScreens(main);
            main.Left = -30000;
            main.Top = -30000;
            var fixtureIndex = new IndexStore(profile);
            for (var i = 0; i < 105; i++)
            {
                fixtureIndex.Replace("ui-page", $"测试分页-{i:D3}.txt", i % 2, 1, "ui", new([new("", "txt", [new("正文", "UiPageNeedle")])]));
            }
            Check(Themes.All.Length == 24 && Themes.Categories.Length == 6, "完整 24 套主题和六分类");
            foreach (var theme in Themes.All)
            {
                main.PreviewPalette(main.Appearance with
                {
                    Theme = theme.Name
                });
                var hover = ((SolidColorBrush)app.Resources["CaptionHoverBrush"]).Color;
                var pressed = ((SolidColorBrush)app.Resources["CaptionPressedBrush"]).Color;
                Check(hover != pressed && PaletteColors.Contrast(hover, ((SolidColorBrush)app.Resources["CaptionHoverTextBrush"]).Color) >= 4.5 && PaletteColors.Contrast(pressed, ((SolidColorBrush)app.Resources["CaptionPressedTextBrush"]).Color) >= 4.5, "标题栏悬停和按下图标对比度：" + theme.Name);
                Check(((SolidColorBrush)app.Resources["TextBrush"]).Color == theme.Text, "主题文字资源：" + theme.Name);
            }
            main.ChooseTheme("香芋啵啵");
            var saved = Task.Run(() => client.Call<Settings>("settings")).GetAwaiter().GetResult();
            Check(saved.Theme == "香芋啵啵", "主题通过主机持久化");
            var custom = new CustomPalette { ColorCount = 3, Colors = ["#FF2288", "#2288FF", "#22DDCC"] };
            main.PreviewPalette(main.Appearance with
            {
                Theme = Themes.CustomName("神桃美学"),
                CustomPalettes = new()
                {
                    ["神桃美学"] = custom
                }
            });
            main.PersistAppearance();
            saved = Task.Run(() => client.Call<Settings>("settings")).GetAwaiter().GetResult();
            Check(saved.CustomPalettes["神桃美学"].ColorCount == 3 && saved.CustomPalettes["神桃美学"].Colors.SequenceEqual(custom.Colors), "分类三色配色保存恢复");
            var gradient = Themes.BackgroundBrush(Themes.Current(saved));
            Check(gradient.GradientStops.Count == 3, "实际背景包含三个颜色点");
            foreach (var (name, example) in new[] { ("Extension", "pdf"), ("PathFilter", "报表") })
            {
                var input = (TextBox)main.FindName(name);
                var hint = ((Grid)input.Parent).Children.OfType<TextBlock>().Single();
                Check(input.Text.Length == 0 && hint.Visibility == Visibility.Visible && !hint.IsHitTestVisible, name + " 空框提示可见且不拦截鼠标");
                input.Text = example;
                Check(hint.Visibility == Visibility.Collapsed, name + " 输入后隐藏提示");
                input.Clear();
                Check(hint.Visibility == Visibility.Visible, name + " 清空后恢复提示");
            }
            var queryInput = (TextBox)main.FindName("Query");
            var resultList = (ListBox)main.FindName("Results");
            var forward = (Button)main.FindName("NextResultButton");
            var back = (Button)main.FindName("PreviousResultButton");
            var pageLabel = (TextBlock)main.FindName("ResultPageNumber");
            queryInput.Text = "UiPageNeedle";
            typeof(MainWindow).GetMethod("SearchClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, [main, new RoutedEventArgs()]);
            Pump(450);
            Check(resultList.Items.Count == 100 && forward.IsEnabled && !back.IsEnabled && pageLabel.Text == "第 1 页", "搜索界面首页默认100条，可续查");
            var firstIds = resultList.Items.Cast<Hit>().Select(hit => hit.Id).ToArray();
            fixtureIndex.Replace("ui-page", "搜索开始后的新增文件.txt", 999, 1, "ui", new([new("", "txt", [new("正文", "UiPageNeedle")])]));
            forward.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(450);
            var resultStatus = (TextBlock)main.FindName("ResultStatus");
            Check(resultList.Items.Count == 5 && !forward.IsEnabled && back.IsEnabled && pageLabel.Text == "第 2 页" && resultStatus.Text.Contains("索引已更新"), "索引更新后界面仍加载下一页并提示重新搜索");
            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(resultList.Items.Cast<Hit>().Select(hit => hit.Id).SequenceEqual(firstIds), "搜索界面返回缓存页，结果顺序不变");
            Render((FrameworkElement)((Window)main).Content, System.IO.Path.Combine(output, "搜索分页.png"), 1480, 900);
            queryInput.Text = "OtherSearch";
            Check(resultList.Items.Count == 0 && !forward.IsEnabled && !back.IsEnabled, "搜索条件变化后清除旧页");
            queryInput.Clear();
            Render((FrameworkElement)((Window)main).Content, System.IO.Path.Combine(output, "主窗口.png"), 1480, 900);
            var palette = new PaletteWindow(main) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000 };
            palette.Show();
            Pump();
            Render((FrameworkElement)((Window)palette).Content, System.IO.Path.Combine(output, "超级调色盘13.png"), 1080, 880);
            palette.Close();
            var picker = new ColorPickerPanel();
            Render(picker, System.IO.Path.Combine(output, "自定义取色器.png"), 420, 340);
            var selector = new FormatSelector(IndexFormats.Defaults);
            Check(selector.Selection.Contains("txt") && !selector.Selection.Contains("log") && !selector.Selection.Contains("png"), "分类控件默认排除 log 与图片");
            Render(selector, System.IO.Path.Combine(output, "默认索引格式.png"), 800, 1300);
            var previewSegments = (System.Windows.Controls.ComboBox)main.FindName("Segments");
            var previewBox = (System.Windows.Controls.RichTextBox)main.FindName("PreviewText");
            previewSegments.ItemsSource = new[] { new Segment("全文", "12345🐱6789") };
            previewSegments.SelectedIndex = 0;
            Check(new System.Windows.Documents.TextRange(previewBox.Document.ContentStart, previewBox.Document.ContentEnd).Text.Contains("🐱"), "设置保存前已显示选中的完整预览片段");
            var advancedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            advancedTimer.Tick += (_, _) =>
            {
                advancedTimer.Stop();
                var window = app.Windows.OfType<ThemedWindow>().Single(w => w.Title == "索引与资源设置");
                var titlePanel = ((DockPanel)((Border)((Window)window).Content).Child).Children.OfType<DockPanel>().Single();
                var closeButton = titlePanel.Children.OfType<Button>().Single();
                Check(closeButton.Style == app.Resources["CloseCaptionButton"] && closeButton.Content is System.Windows.Shapes.Path, "弹框复用主窗口关闭样式和矢量图标");
                var panel = (DockPanel)window.Content!;
                var scroll = panel.Children.OfType<ScrollViewer>().Single();
                var groups = ((StackPanel)scroll.Content).Children.OfType<Expander>().ToArray();
                Check(groups.Select(group => (string)group.Header).SequenceEqual(new[] { "高级解析与识别", "高级搜索", "高级预览" }), "高级设置分为解析识别、搜索和预览三组");
                var values = new[] { "321", "345678", "456789", "1900", "3", "2", "3", "640", "16", "7", "19", "6" };
                var fields = groups.SelectMany(group => ((StackPanel)group.Content).Children.OfType<TextBox>()).ToArray();
                for (var i = 0; i < fields.Length; i++)
                    fields[i].Text = values[i];
                foreach (var group in groups)
                    group.IsExpanded = true;
                scroll.UpdateLayout();
                scroll.ScrollToBottom();
                Render((FrameworkElement)((Window)window).Content, System.IO.Path.Combine(output, "高级资源设置.png"), 590, 760);
                panel.Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };
            advancedTimer.Start();
            typeof(MainWindow).GetMethod("OpenSettings", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, [main, new RoutedEventArgs()]);
            Pump(600);
            saved = Task.Run(() => client.Call<Settings>("settings")).GetAwaiter().GetResult();
            Check(saved.MaxArchiveDocuments == 321 && saved.MaxStructuredXmlChars == 345678 && saved.MaxOcrImagePixels == 456789 && saved.PdfRenderWidth == 1900 && saved.HtmlCleanupTimeoutSeconds == 3 && saved.OcrConcurrency == 2 && saved.OcrThreads == 3 && saved.RegexTimeoutMilliseconds == 640 && saved.SearchBudgetSeconds == 16 && saved.SearchResultLimit == 7 && saved.SearchResultCeiling == 19 && saved.PreviewTextChars == 6, "各高级设置通过实际界面保存并由后台返回");
            var previewContent = new System.Windows.Documents.TextRange(previewBox.Document.ContentStart, previewBox.Document.ContentEnd).Text;
            Check(previewContent.StartsWith("12345") && !previewContent.Contains("🐱") && previewContent.Contains("6 个 UTF-16"), "保存设置后立即刷新同一片段，并避免截断表情字符");
            var folder = new FolderPicker(main) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000 };
            folder.Show();
            Pump();
            var tree = ((DockPanel)folder.Content!).Children.OfType<TreeView>().Single();
            var drive = tree.Items.OfType<TreeViewItem>().First(item => (string)item.Tag == System.IO.Path.GetPathRoot(profile.Root));
            drive.IsExpanded = true;
            Check(((StackPanel)drive.Header).Children[0] is IndexIcon && drive.Items.OfType<TreeViewItem>().Any(item => ((StackPanel)item.Header).Children[0] is IndexIcon), "目录选择器显示磁盘和文件夹图标");
            Render((FrameworkElement)((Window)folder).Content, System.IO.Path.Combine(output, "选择搜索目录.png"), 700, 650);
            folder.Close();
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = profile.Database, DefaultTimeout = 5 }.ToString()))
            {
                db.Open();
                using var seed = db.CreateCommand();
                seed.CommandText = """
                    WITH RECURSIVE nums(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM nums WHERE n<105)
                    INSERT INTO index_history(worker,path,state,error,at) SELECT 1,'测试目录\样本-'||n||'.txt','已索引','',1700000000000 FROM nums;
                    INSERT INTO files(source,path,modified,size,generation,state,error) VALUES('ui','测试目录\占用.txt',1,1,'ui','失败','文件正被其他程序占用。');
                    """;
                seed.ExecuteNonQuery();
            }
            var historyWindow = new IndexRecordsWindow(main, client, false, () => null) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000 };
            historyWindow.Show();
            Pump(420);
            var historyPanel = (DockPanel)historyWindow.Content!;
            var records = historyPanel.Children.OfType<ListBox>().Single();
            var historyButtons = historyPanel.Children.OfType<StackPanel>().Single().Children.OfType<WrapPanel>().Single().Children;
            var nextPage = historyButtons.OfType<Button>().Single(button => (string)button.Content == "下一页");
            Check(records.Items.Count == 80 && nextPage.IsEnabled && VirtualizingPanel.GetVirtualizationMode(records) == VirtualizationMode.Recycling, "最近完成列表首屏只加载一页并启用虚拟化");
            Render((FrameworkElement)((Window)historyWindow).Content, System.IO.Path.Combine(output, "索引任务与文件.png"), 960, 650);
            nextPage.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(350);
            Check(records.Items.Count == 25 && !nextPage.IsEnabled, "最近完成窗口可翻过第100条");
            ConfirmClear(historyWindow, historyButtons.OfType<Button>().Single(button => (string)button.Content == "清空最近完成"));
            Check(records.Items.Count == 0, "从历史第二页清空后返回空列表");
            historyWindow.Close();
            var issuesWindow = new IndexRecordsWindow(main, client, true, () => null) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000 };
            issuesWindow.Show();
            Pump(420);
            var issuePanel = (DockPanel)issuesWindow.Content!;
            var issueRows = issuePanel.Children.OfType<ListBox>().Single();
            Check(issueRows.Items.Count == 1 && issueRows.SelectionMode == SelectionMode.Extended, "问题文件窗口显示独立问题记录并支持多选");
            Render((FrameworkElement)((Window)issuesWindow).Content, System.IO.Path.Combine(output, "问题文件.png"), 960, 650);
            var issueButtons = issuePanel.Children.OfType<StackPanel>().Single().Children.OfType<WrapPanel>().Single().Children;
            var retryAllButton = issueButtons.OfType<Button>().Single(button => (string)button.Content == "全部重试");
            Check(retryAllButton.IsEnabled, "问题文件窗口有全部重试按钮，且无需选中记录");
            var searchBar = issuePanel.Children.OfType<DockPanel>().Single();
            var issueSearch = searchBar.Children.OfType<TextBox>().Single();
            var resetSearch = searchBar.Children.OfType<Button>().Single();
            var clearIssues = issueButtons.OfType<Button>().Single(button => (string)button.Content == "清空问题列表");
            issueRows.SelectedIndex = 0;
            issueSearch.Text = "不存在的记录-123";
            Check(issueRows.SelectedItems.Count == 0 && !clearIssues.IsEnabled, "搜索条件变动立即清除选择并禁止全局清空");
            resetSearch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            issueSearch.Text = "不存在的记录-456";
            Pump(600);
            Check(issueRows.Items.Count == 0 && !retryAllButton.IsEnabled && (string)retryAllButton.Content == "重试全部匹配", "快速更改条件后旧查询结果不会覆盖最新筛选");
            issueSearch.Text = "其他程序占用";
            Pump(550);
            Check(issueRows.Items.Count == 1 && retryAllButton.IsEnabled && !clearIssues.IsEnabled, "输入部分错误描述后启用重试全部匹配");
            retryAllButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(350);
            resetSearch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(350);
            Check(issueRows.Items.Count == 1 && clearIssues.IsEnabled, "清除搜索后恢复问题记录与按钮");
            retryAllButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(400);
            var issueFeedback = issuePanel.Children.OfType<StackPanel>().Single().Children.OfType<TextBlock>().Single();
            Check(issueFeedback.Text.Contains("已排队 0 个文件，跳过 1 个"), "全部重试按钮显示后台返回的排队和跳过数量");
            ConfirmClear(issuesWindow, issueButtons.OfType<Button>().Single(button => (string)button.Content == "清空问题列表"));
            Check(issueRows.Items.Count == 0, "清空问题按钮隐藏现有问题");
            var viewed = issueButtons.OfType<CheckBox>().Single();
            issueSearch.Text = "其他程序占用";
            Pump(450);
            Check(issueRows.Items.Count == 0, "已查看记录在未勾选时不命中");
            viewed.IsChecked = true;
            viewed.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Pump(350);
            Check(issueRows.Items.Count == 1 && issueSearch.Text == "其他程序占用" && !clearIssues.IsEnabled, "勾选已查看保留关键词并立即命中先前隐藏的记录");
            issuesWindow.Close();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                var dialog = app.Windows.OfType<ThemedWindow>().First(w => w.Title == "移除搜索目录");
                Render((FrameworkElement)((Window)dialog).Content, System.IO.Path.Combine(output, "移除确认.png"), 540, 290);
                var panel = (DockPanel)dialog.Content!;
                var row = panel.Children.OfType<StackPanel>().First();
                row.Children.OfType<Button>().First(b => (string)b.Content == "取消").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };
            timer.Start();
            Check(ThemedMessage.Show(main, "停止该目录的索引任务并移除索引记录。磁盘文件和文件夹会保留。", "移除搜索目录", MessageBoxButton.YesNo) == MessageBoxResult.No, "移除确认的取消按钮返回否");
            Task.Run(() => client.Call<bool>("stop")).GetAwaiter().GetResult();
            host.WaitForExit(10000);
            var tray = (System.Windows.Forms.NotifyIcon)typeof(MainWindow).GetField("tray", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;
            tray.ContextMenuStrip!.Items[2].PerformClick();
            Pump(3800);
            Check(!main.IsVisible, "后台已经退出时仍能通过退出全部关闭界面");
            Console.WriteLine("界面验证全部通过：" + passed);
            return 0;
        }
        finally
        {
            if (!host.HasExited)
            {
                Task.Run(() => client.Call<bool>("stop")).GetAwaiter().GetResult();
                host.WaitForExit(10000);
            }
            if (main != null && main.IsVisible)
            {
                typeof(MainWindow).GetField("quitting", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(main, true);
                main.Close();
            }
            app.Shutdown();
        }
    }
}
