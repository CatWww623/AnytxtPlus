# AnytxtPlus

AnytxtPlus 是一款适用于 Windows x64 的离线全文搜索工具。添加本地目录后，可以用关键词、短语或正则表达式查找文档和压缩包内的文字，在同一窗口预览命中位置。

[下载最新 Windows x64 便携版](https://github.com/CatWww623/AnytxtPlus/releases/latest)

## 开始使用

1. 在 Releases 页面的 **Assets** 下下载 `AnytxtPlus-v1.0.5-win-x64.zip`，将整个压缩包解压到本地目录。
2. 双击 `App\AnytxtPlus.App.exe`。请保留同级的 `Host` 文件夹，界面会自动启动索引后台。
3. 点击「添加」选择本机搜索目录，建立索引后输入关键词。可在格式选择和排除规则里调整索引范围。

发布包自带 .NET 运行时和离线文字识别模型。如果目标电脑提示缺少 Visual C++ 运行库，可使用包内 `Prerequisites\vc_redist.x64.exe`。默认索引、设置和日志保存在 `%LOCALAPPDATA%\AnytxtPlus`。共享电脑请留意索引中保存的文件正文。

## 搜索与索引

- 支持普通文本、源码、网页、PDF、Office 文档、常见压缩包和为知笔记（.ziw）。部分旧式专有格式依赖系统安装的内容过滤器。
- 支持正则搜索、后缀和路径过滤、结果分页、文字与命中位置预览。
- 使用本地 NTFS 主文件表建立清单，结合变更日志和目录通知更新索引。读取卷需要相应权限；若程序提示无法打开卷，可以从托盘退出界面及后台，再以管理员身份启动。
- 图片和扫描文档支持离线文字识别。对于只有图片正文的为知笔记，会识别笔记内部引用的图片，并分段处理长图。证书加密的为知笔记需先在原客户端解密。
- 支持编辑索引限额、查看任务进度、定位和重试问题文件。

## 从源码构建

使用 Windows x64、.NET 10 SDK 和 PowerShell 7。在仓库根目录执行：

```powershell
dotnet build AnytxtPlus.slnx
pwsh -File ./scripts/publish-portable.ps1
```

默认发布到 `artifacts\public-win-x64`。可以用 `-OutputDirectory` 指定一个空目录。开发构建需要通过 NuGet 还原依赖。Release 提供预构建程序。

构建 Debug 配置后，可以分别运行三个验证项目。范围测试使用独立配置和测试目录，完整验证需要可读取 NTFS 卷的权限；界面测试需要 Windows 桌面会话。

```powershell
dotnet run --no-build --project tests/AnytxtPlus.Tests
dotnet run --no-build --project tests/AnytxtPlus.ScopeTests
dotnet run --no-build --project tests/AnytxtPlus.UiTests -- --profile ./artifacts/ui-test-profile
```

## 许可

项目自有代码采用 [MIT 许可证](LICENSE)。运行时、解析器和识别模型等第三方组件遵循[各自许可](THIRD-PARTY-NOTICES.md)。
