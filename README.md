# Local Translator

[简体中文](README_CN.md)

A portable Windows x64 translator using a local Hy-MT3 model and llama.cpp with CUDA. The target machine needs a compatible NVIDIA driver.

## Run the portable app

1. Copy or move the entire release directory and open `Translator.exe`. The .NET and Windows App SDK runtime files are included.
2. Start the service, enter text, and select Translate. The default translation direction is English to Simplified Chinese. Search the language picker by its displayed name, English name, or language code. The source picker supports automatic detection. The target language is explicit.
3. Closing the main window leaves the app in the Windows notification area. Right-click its tray icon to reopen the window, control the service, or exit. Opening `Translator.exe` again in the same Windows session brings the existing window forward, including when it is hidden in the tray.

Stopping the service or exiting the app stops admitting new requests and finishes accepted work. While it drains, choose Force stop or Force exit to cancel queued and active requests.

## App language packs

The app defaults to English. Choose the interface language in Settings. This choice is independent of the translation source and target and is stored in `%LOCALAPPDATA%\LocalTranslator\settings.json`.

The portable release includes `Languages/en.json` and `Languages/zh-CN.json`. To add a language, use the English pack as a key reference and place a new JSON dictionary in `Languages`, named for its locale, such as `fr.json`. Include a nonempty `appTitle` to register the pack. Reopen the app to discover the pack, then select it in Settings. Missing strings fall back to English. An embedded English copy also covers missing English strings or a missing `en.json` file.

## Translation profiles

The standard profile uses `models\Hy-MT3-7B-Q8_0.gguf`. The lightweight profile uses `models\Hy-MT3-1.8B-Q4_K_M.gguf`. Choose the profile in Settings. With the service running, requests already accepted finish on their original model. The service assigns subsequent requests to the selected model when it accepts the switch command. They wait within their request deadline while the old model drains and the selected model loads. The API stays available on the same address. Keep both model files in the portable directory to switch between them.

For a standalone service launch, pass `--profile standard` or `--profile lightweight` to `Translator.Service.exe`. The default is `standard`, and `modelProfile` can also be set in `translator.settings.json`. A missing model is reported during startup. The API address and translation request format work the same way with either profile.

## Local API

The default address is `http://127.0.0.1:18765`. Use `GET /health` to check readiness. Synchronous plain-text translation uses the Google Cloud Translation v3 request format.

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

The `translations` array matches `contents` in order. Omit `sourceLanguageCode` to detect the source language. `targetLanguageCode` is required. Queueing and inference share a 600-second default deadline.

Each request accepts up to 30,000 Unicode code points across all `contents`, including whitespace. The service divides long items into shorter pieces, preserves line endings and blank lines, and returns one reassembled translation for each input item. All pieces of an item use the model assigned when the request was admitted. [Google Cloud Translation content limits](https://docs.cloud.google.com/translate/quotas#content_limit_per_request)

Offline Lingua checks short phrases containing spaces first. The service uses the result when its score and lead meet the thresholds. Other input uses the Hy-MT3 detection flow. If detection remains inconclusive, the service returns the original segment at the same position with `detectedLanguageCode` set to `und` and continues translating the remaining segments. The published `Lingua` directory contains the CPU language models and license.

An optional `translator.settings.json` next to `Translator.Service.exe` supports settings such as `{"requestTimeoutSeconds":300}`. Restart the service after editing. For Hyper-V clients, set `bindAddress` to the host virtual adapter's IPv4 address and restrict access using the host firewall.

## Publish from source

The default asset locations are `models` and `runtime/llama.cpp` under `artifacts/release/Translator`. After cloning, supply the [models and runtime](IMPLEMENTATION_PLAN.md#model-and-runtime). Run the following commands in PowerShell from the project root.

### Update the local app

Exit the tray app and stop the service before running this command.

```powershell
.\scripts\Publish-Portable.ps1 -UpdateLocal
```

The script stages both projects before installing the program files into `artifacts/release/Translator`. Models, the llama.cpp runtime, local settings and extra language packs stay in place. To roll back source changes, check out the desired Git revision and rebuild. For revisions that predate this option, use their packaging command with explicit asset paths.

### Create a standalone package

Choose a new output directory for distribution.

```powershell
.\scripts\Publish-Portable.ps1 -OutputPath '.\artifacts\builds\win-x64'
```

The publisher copies both models and the runtime into the new directory. Pass `-StandardOnly` to include only the 7B model. Override the asset sources with `-ModelPath`, `-LightweightModelPath` and `-RuntimePath` as needed.

The output includes `Translator.exe`, `Translator.Service.exe`, language packs, the selected GGUF assets in `models`, and the complete `runtime\llama.cpp` directory. The standard model and llama.cpp runtime total about 10.2 GB before application and framework files. The lightweight model adds about 1.35 GB when included. [Tencent lightweight model files and license](https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/tree/main)

## Repository layout

- `src/LocalTranslator.App` manages the main window, tray, editor state, and local service client.
- `src/LocalTranslator.Service` owns the local control endpoint, translation API, scheduling, and llama.cpp process lifetime.
- `src/LocalTranslator.PortableAssets` resolves model and runtime paths relative to each executable.
- `scripts` contains the portable publishing script and API acceptance harness.
- `artifacts/release` contains the current portable release. `artifacts/verification` contains local test evidence.
- [Implementation plan](IMPLEMENTATION_PLAN.md) documents the delivery and acceptance requirements.

## Local storage and Git

Use Git commits to record source changes. Git ignores `artifacts/`, build outputs and GGUF files. When removing old packages from `artifacts/builds`, keep `artifacts/release/Translator`. It holds the local copy of the models and inference runtime.
