using System;
using System.IO;
using System.Text;
using System.Windows;

namespace AnytxtPlus.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs args)
    {
        base.OnStartup(args);
        DispatcherUnhandledException += (_, e) =>
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AnytxtPlus");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "app-errors.log"), DateTimeOffset.Now + " " + e.Exception + "\r\n", new UTF8Encoding(false));
            ThemedMessage.Show(e.Exception.Message, "AnytxtPlus", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };
        Themes.Apply(new AnytxtPlus.Core.Settings());
        MainWindow = new MainWindow();
        MainWindow.Show();
    }
}
