using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using AnytxtPlus.Core;

namespace AnytxtPlus.App;

internal sealed class FormatSelector : StackPanel
{
    private readonly Dictionary<string, CheckBox> items = [];
    internal List<string> Selection => items.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToList();
    internal FormatSelector(IEnumerable<string> selected)
    {
        var enabled = selected.ToHashSet(System.StringComparer.OrdinalIgnoreCase);
        foreach (var group in IndexFormats.Groups)
        {
            var category = new CheckBox { Content = group.Name, IsChecked = group.Extensions.Split(' ').Any(enabled.Contains), FontWeight = FontWeights.SemiBold };
            var wrap = new WrapPanel { Margin = new Thickness(16, 0, 0, 10) };
            var changing = false;
            var children = new List<CheckBox>();
            foreach (var extension in group.Extensions.Split(' '))
            {
                var check = new CheckBox { Content = "." + extension, IsChecked = enabled.Contains(extension), MinWidth = 105, Margin = new Thickness(6, 7, 6, 7) };
                if (extension is "doc" or "ppt" or "rtf" or "wps" or "one" or "chm" or "msg")
                    check.ToolTip = "此格式需要本机提供相应 Windows 文本筛选组件。";
                if (extension == "log")
                    check.ToolTip = "默认不勾选。排除规则优先；启用日志索引还需移除目录规则中的 *.log。";
                items.Add(extension, check);
                children.Add(check);
                void Update()
                {
                    if (changing)
                        return;
                    changing = true;
                    category.IsChecked = children.Any(c => c.IsChecked == true);
                    changing = false;
                }
                check.Checked += (_, _) => Update();
                check.Unchecked += (_, _) => Update();
                wrap.Children.Add(check);
            }
            category.Click += (_, _) =>
            {
                changing = true;
                foreach (var child in children)
                    child.IsChecked = category.IsChecked;
                changing = false;
            };
            Children.Add(category);
            Children.Add(wrap);
        }
    }
}
