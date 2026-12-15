# 本地翻译

[English](README.md)

本地翻译是一款 Windows x64 便携翻译工具。它通过 llama.cpp 和 CUDA 在本机运行 Hy-MT3 模型，需要支持 CUDA 的 NVIDIA 显卡和兼容驱动。便携包自带 .NET 和 Windows App SDK 运行时。

## 开始使用

1. 打开便携目录中的 `Translator.exe`。如果要迁移到其他位置，请移动整个目录。
2. 点击「启动服务」，输入原文，再点击「翻译」。默认方向是英语 → 简体中文。源语言可选「自动识别」。语言选择器支持按显示名称、英文名称或语言代码搜索。
3. 点击窗口右上角的 × 会把窗口隐藏到 Windows 通知区域。右键托盘图标可以打开窗口、启动或停止服务，也可以退出软件。在同一 Windows 会话中再次打开 `Translator.exe` 会唤醒已有窗口。托盘驻留期间会保留原文、译文和语言选择。

停止服务或退出时，软件先停止接收新请求，再处理完已接收的任务。等待期间可以选择「强制停止」或「强制退出」，取消正在处理和排队中的任务。

## 选择模型

| 模式 | 模型文件 |
| --- | --- |
| 标准（7B） | `models/Hy-MT3-7B-Q8_0.gguf` |
| 轻量（1.8B） | `models/Hy-MT3-1.8B-Q4_K_M.gguf` |

在设置中可以直接切换模型。以服务接受切换指令为界，已经接收的请求继续由原模型处理。新请求会等待所选模型加载，等待也计入请求超时。切换期间 API 地址保持不变。

独立启动 `Translator.Service.exe` 时，可用 `--profile standard` 或 `--profile lightweight` 选择模型。默认是 `standard`，也可以在同目录的 `translator.settings.json` 中设置 `modelProfile`。

## 界面语言

界面默认使用英文，可在设置中切换为简体中文。界面语言独立于翻译所用的源语言和目标语言，偏好保存在 `%LOCALAPPDATA%\LocalTranslator\settings.json`。

便携包内置 `Languages/en.json` 和 `Languages/zh-CN.json`。添加语言时，可参考英文包的键名创建 JSON 文件，例如 `Languages/fr.json`。文件需要包含非空的 `appTitle`。重新打开软件后，即可在设置中选用该语言包。缺少的文案会回退到英文。

## 本地 API

默认地址为 `http://127.0.0.1:18765`。可用 `GET /health` 查看服务状态。同步纯文本翻译采用 Google Cloud Translation v3 的请求格式。

```powershell
$body = @{
    contents = @('Hello!')
    mimeType = 'text/plain'
    sourceLanguageCode = 'en'
    targetLanguageCode = 'zh-CN'
} | ConvertTo-Json
Invoke-RestMethod 'http://127.0.0.1:18765/v3/projects/local:translateText' `
    -Method Post -ContentType 'application/json; charset=utf-8' -Body $body
```

- 省略 `sourceLanguageCode` 可启用自动识别，`targetLanguageCode` 必填。`translations` 与 `contents` 按顺序一一对应。
- 每次请求的 `contents` 合计最多 30,000 个 Unicode 码点，包含空白字符。长文本会分段翻译再合并，保留原有换行和空行。多行 Markdown 中的围栏代码块原样保留，标题和列表标记也会保留。
- 对符合条件的短语，服务先尝试用离线 Lingua 识别语言，再按需要交给模型识别。无法确定语言的片段会保留原文，其他可识别的片段继续翻译。
- 排队和推理共用默认 600 秒的请求时限。如需调整，可在 `Translator.Service.exe` 旁的 `translator.settings.json` 中设置，例如 `{"requestTimeoutSeconds":300}`。修改后重启服务。

## 从源码发布

默认从 `artifacts/release/Translator` 读取 `models` 中的模型和 `runtime/llama.cpp` 中的运行时。首次克隆后，请按[模型和运行时清单](IMPLEMENTATION_PLAN.md#model-and-runtime)准备这些文件。以下命令在项目根目录的 PowerShell 中运行。

### 日常更新

从托盘退出程序并停止服务，然后运行

```powershell
.\scripts\Publish-Portable.ps1 -UpdateLocal
```

脚本先在临时目录中编译界面和服务，成功后将程序文件更新到 `artifacts/release/Translator`。模型、llama.cpp 运行时、本地设置和额外的语言包会留在原位。回退代码版本时，切换到目标 Git 提交后重新构建即可。回退到不支持此参数的旧版本时，请使用该版本的打包命令并显式指定资源路径。

### 生成独立便携包

需要分发时，指定一个尚不存在的输出目录。

```powershell
.\scripts\Publish-Portable.ps1 -OutputPath '.\artifacts\builds\win-x64'
```

独立包会复制模型和运行时，默认包含两套模型。加上 `-StandardOnly` 可只打包 7B 模型。可用 `-ModelPath`、`-LightweightModelPath` 和 `-RuntimePath` 指定其他来源。打包完成后可以单独移动整个输出目录。

## 目录说明

| 路径 | 用途 |
| --- | --- |
| `src/LocalTranslator.App` | WinUI 界面、托盘和服务客户端 |
| `src/LocalTranslator.Service` | 本地 API、任务调度和推理进程管理 |
| `src/LocalTranslator.PortableAssets` | 解析便携目录下的模型和运行时路径 |
| `scripts` | 发布脚本和 API 验收工具 |
| `artifacts/release/Translator` | 本地程序、模型和运行时 |
| `artifacts/builds` | 按需生成的独立便携包 |
| `artifacts/verification` | 测试记录和模型对比 |

[实施计划](IMPLEMENTATION_PLAN.md)

## 本地存储与 Git

Git 记录源码变更，忽略 `artifacts/`、编译产物和 GGUF 文件。清理旧包时请保留 `artifacts/release/Translator`，这里存放着本地唯一一份模型和推理运行时。
