using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace AnytxtPlus.App;

internal static class Dialogs
{
    internal static void Notice(Window owner, string title, string message)
    {
        ThemedMessage.Show(owner, message, title);
    }
}
internal static class ThemedMessage
{
    internal static MessageBoxResult Show(string text, string title, MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None) => Show(Application.Current.MainWindow, text, title, buttons, image);
    internal static MessageBoxResult Show(Window? owner, string text, string title, MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None, string? acceptText = null)
    {
        var dialog = new ThemedWindow { Owner = owner, Title = title, Width = 540, Height = 290, MinWidth = 420, MinHeight = 220, ShowInTaskbar = owner == null };
        var result = MessageBoxResult.Cancel;
        var panel = new DockPanel { Margin = new Thickness(22, 8, 22, 20) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        if (buttons == MessageBoxButton.YesNo)
        {
            var cancel = new Button { Content = "取消", MinWidth = 90, IsCancel = true, IsDefault = true };
            cancel.Click += (_, _) => { result = MessageBoxResult.No; dialog.Close(); };
            row.Children.Add(cancel);
        }
        var accept = new Button { Content = acceptText ?? (buttons == MessageBoxButton.YesNo ? "停止并移除索引" : "确定"), MinWidth = 100, IsDefault = buttons != MessageBoxButton.YesNo };
        accept.Click += (_, _) => { result = buttons == MessageBoxButton.YesNo ? MessageBoxResult.Yes : MessageBoxResult.OK; dialog.Close(); };
        row.Children.Add(accept);
        DockPanel.SetDock(row, Dock.Bottom);
        panel.Children.Add(row);
        panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 25 });
        dialog.Content = panel;
        dialog.ShowDialog();
        return result;
    }
}
internal sealed class FolderPicker : ThemedWindow
{
    internal string SelectedPath { get; private set; } = "";
    internal FolderPicker(Window owner)
    {
        Owner = owner;
        Title = "选择搜索目录";
        Width = 700;
        Height = 650;
        var panel = new DockPanel { Margin = new Thickness(20, 4, 20, 20) };
        var path = new TextBox { ToolTip = "可以直接输入或粘贴完整目录路径" };
        System.Windows.Automation.AutomationProperties.SetName(path, "目录路径");
        DockPanel.SetDock(path, Dock.Top);
        panel.Children.Add(path);
        var choose = new Button { Content = "选择此目录", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 110, Margin = new Thickness(0, 14, 0, 0) };
        choose.Click += (_, _) =>
        {
            if (!Directory.Exists(path.Text))
            {
                Dialogs.Notice(this, "目录不可用", "请输入或选择一个可以访问的目录。");
                return;
            }
            SelectedPath = Path.GetFullPath(path.Text);
            DialogResult = true;
        };
        DockPanel.SetDock(choose, Dock.Bottom);
        panel.Children.Add(choose);
        var tree = new TreeView();
        tree.SetResourceReference(Control.BackgroundProperty, "InputBrush");
        tree.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        tree.SelectedItemChanged += (_, _) => { if (tree.SelectedItem is TreeViewItem item) path.Text = (string)item.Tag; };
        TreeViewItem Node(string directory, bool drive = false)
        {
            var name = drive ? directory : Path.GetFileName(directory.TrimEnd('\\'));
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(new IndexIcon(drive ? IndexIcon.Drive : IndexIcon.Folder));
            header.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
            var node = new TreeViewItem { Header = header, Tag = directory };
            System.Windows.Automation.AutomationProperties.SetName(node, name);
            node.SetResourceReference(Control.ForegroundProperty, "TextBrush");
            node.Items.Add("展开以查看子目录");
            node.Expanded += (_, e) =>
            {
                if (e.OriginalSource != node || node.Items.Count != 1 || node.Items[0] is not string)
                    return;
                node.Items.Clear();
                try
                {
                    foreach (var child in Directory.EnumerateDirectories(directory))
                        node.Items.Add(Node(child));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    node.Items.Add("无法读取子目录");
                }
            };
            return node;
        }
        foreach (var drive in DriveInfo.GetDrives())
            tree.Items.Add(Node(drive.Name, drive: true));
        panel.Children.Add(tree);
        Content = panel;
    }
}
