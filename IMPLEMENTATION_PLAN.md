# Portable WinUI Translation App Implementation Plan

## Scope and architecture

Ship a self-contained, unpackaged Windows x64 app built with C# and WinUI 3. Users can launch `Translator.exe` from the extracted directory, start the service, and translate text. The default translation direction is English to Simplified Chinese.

WinUI, the Kestrel scheduler, and `llama-server` run in separate processes. The scheduler owns admission, inference, and service state. A fixed local control endpoint lets a relaunched GUI reconnect even if the API port has changed. The scheduler acquires a machine-wide single-instance lock before launching inference.

## Model and runtime

| Asset | Source | Portable location |
| --- | --- | --- |
| Hy-MT3-7B Q8_0 | `artifacts/release/Translator/models/Hy-MT3-7B-Q8_0.gguf` | `models\Hy-MT3-7B-Q8_0.gguf` |
| Hy-MT3-1.8B Q4_K_M | `artifacts/release/Translator/models/Hy-MT3-1.8B-Q4_K_M.gguf` | `models\Hy-MT3-1.8B-Q4_K_M.gguf` |
| llama.cpp b13002, Windows x64, CUDA 12.4 | `artifacts/release/Translator/runtime/llama.cpp` | `runtime\llama.cpp\` |

| Model | Bytes | SHA-256 |
| --- | ---: | --- |
| 7B Q8_0 | 8,725,748,608 | `f116ef733c802630375183ba5f6c8f92506f2d354ed708f5b2b9efb7cf621849` |
| 1.8B Q4_K_M | 1,348,432,160 | `bae6e591103654ff43ef0de7d1492f6e6df1f955505f6bb2cc52e86fc399a942` |

Test with the full runtime directory and retain the server, dependent DLLs, and bundled licenses. Resolve model and runtime paths relative to the executable so both can be replaced independently.

[Tencent 7B](https://huggingface.co/tencent/Hy-MT3-7B-GGUF/tree/main) · [Tencent 1.8B](https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/tree/main) · [llama.cpp release](https://github.com/ggml-org/llama.cpp/releases/tag/b13002)

## Desktop and tray

- Show service state, a shared start/stop button, and a copyable API address. Permit port edits while stopped. The default port is `18765`.
- Closing the main window leaves the app in the notification area and preserves current service operations. The right-click menu reopens or brings forward the window, starts or stops the service, and exits. While stopping or exiting, the corresponding action becomes Force stop or Force exit.
- Place the source and result side by side. Provide source and target language pickers, swap, Translate, Clear, and Copy translation. Only Translate submits a request. Source detection is optional and translation direction defaults to English to Simplified Chinese.
- Preserve source text, translation, and language choices in memory while the tray process remains alive. A full exit resets them on the next launch.

## Local API

Provide the synchronous plain-text Google Cloud Translation v3 REST contract at `POST /v3/projects/{project}:translateText` and `POST /v3/projects/{project}/locations/global:translateText`. Examples use project `local`. Bind to `127.0.0.1` by default and allow an optional host adapter address for Hyper-V access. Provide `GET /health`. Clients may configure their base URL. Local inference requires no Google account or cloud credentials.

```http
POST /v3/projects/local:translateText
Content-Type: application/json

{"contents":["Hello!"],"mimeType":"text/plain","sourceLanguageCode":"en","targetLanguageCode":"zh-CN"}
```

Each result in `translations` corresponds to a source item in order. Individual requests may complete independently. Omitting `sourceLanguageCode` enables detection and reports the result as `detectedLanguageCode`. Unidentified segments return the original text with `und` while the rest of the batch continues. An omitted target returns `400 INVALID_ARGUMENT`. Use direct HTTP tests to verify compatibility. Older batch clients must switch to these paths and fields.

[Google Cloud Translation v3 method](https://docs.cloud.google.com/translate/docs/reference/rest/v3/projects/translateText)

## Request scheduling and errors

Kestrel admits concurrent requests into a queue without an item-count limit. The scheduler calls local llama.cpp with `HttpClient` and defaults to 16 inference slots with continuous batching. A configurable deadline covers queue wait and inference without resetting between them. The default is 600 seconds.

Expire queued requests and cancel ongoing inference when their deadline expires. A disconnected caller also cancels the associated task. Each request produces at most one terminal response. REST errors follow Google's JSON format with an HTTP `error.code`, canonical `error.status`, readable `error.message`, and `google.rpc.ErrorInfo` with a stable reason.

| Condition | HTTP | Status | Local reason |
| --- | --- | --- | --- |
| Missing or invalid arguments or content beyond the supported size | 400 | `INVALID_ARGUMENT` | `INVALID_TRANSLATION_REQUEST` |
| Force stop or exit while a request is outstanding and the connection is writable | 499 | `CANCELLED` | `SERVICE_FORCE_STOPPED` |
| Service is starting or stopping and cannot accept a new request | 503 | `UNAVAILABLE` | `TRANSLATION_SERVICE_UNAVAILABLE` |
| The overall queue or inference deadline expires | 504 | `DEADLINE_EXCEEDED` | `TRANSLATION_DEADLINE_EXCEEDED` |

A disconnected client cannot receive a response. Once the service has exited, connection failure is handled by the client.

[Google SDK deadline configuration](https://github.com/googleapis/google-cloud-python/blob/main/packages/google-cloud-translate/google/cloud/translate_v3/services/translation_service/transports/base.py) · [Google AIP-193](https://google.aip.dev/193#http11-json-representation) · [Google RPC status codes](https://github.com/googleapis/googleapis/blob/master/google/rpc/code.proto)

## Service lifecycle

1. **Start.** Verify model, runtime, and port. Start the owned llama.cpp process. Report Starting and return 503 until the readiness check succeeds.
2. **Stop.** Admit no new requests and drain accepted work, including queued and active inference. Allow Force stop to cancel both. Keep the API up long enough to deliver cancellation responses to connected clients, then stop the owned process and close the listener. Show Stopped only after inference exits and releases its VRAM.
3. **Exit.** Reuse the two-phase stop flow. A stopped service permits immediate exit. Otherwise, after sending responses and stopping the scheduler and inference process, close the window, remove the tray icon, and exit the GUI.
4. **Recover.** The scheduler owns a Windows Job Object with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` to clean up inference if the scheduler crashes. A GUI crash leaves translation running. A new GUI reconnects to the existing service. Report readable errors and allow retry on startup, port, and inference failures.

[Microsoft Job Object documentation](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects)

## Portable release

Ship the WinUI GUI and service as a Windows x64, self-contained folder, including the .NET and Windows App SDK runtime files. Keep the GGUF separate. Derive asset locations from `AppContext.BaseDirectory` and verify launches from a moved directory containing spaces and Chinese characters.

```text
Translator/
  Translator.exe
  Translator.Service.exe
  models/Hy-MT3-7B-Q8_0.gguf
  models/Hy-MT3-1.8B-Q4_K_M.gguf
  runtime/llama.cpp/llama-server.exe
  Languages/en.json
  Languages/zh-CN.json
  Lingua/
  .NET, Windows App SDK, and llama.cpp runtime files
```

[Microsoft unpackaged WinUI distribution guide](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/unpackage-winui-app?tabs=csharp)

## Delivery and acceptance

1. **Portable foundation.** Publish a self-contained x64 build. Move it and verify a double-click launch, model discovery, and runtime discovery.
2. **Service and tray.** Verify startup, stop, tray menu and reopening, direct exit while stopped, GUI crash reconnection, scheduler crash cleanup, and an occupied port. Launch the GUI again from the same and a second portable folder, including while the first GUI is hidden. Verify one window and one tray icon remain. Compare `nvidia-smi` before, during, and after inference on RTX 3090.
3. **Desktop and API.** Verify the default translation direction, click-only submission, clipboard, preservation across window close, and reset after full exit. Verify the v3 request and error schema, single and multi-segment ordering, auto detection, and missing target handling.
4. **Packaging and load.** Use about 3,000 short English sentences. Verify 16 inference slots, queueing above 16, throughput, and deadlines. Check that long text below the 30,000-code-point request limit translates in input order and retains line endings and blank lines. Translate the complete `README.md` to Simplified Chinese and verify that its fenced code blocks are preserved verbatim. Test both graceful and forced stop/exit, HTTP 499 for canceled requests, process and tray cleanup, listener shutdown, and successful restart. Deliver the portable folder and usage instructions.

## Interface localization and model profiles

Keep active source comments, development documentation, and filenames in English. Store translated interface strings in JSON packs beside the executable. Use English by default and for missing strings. The interface language is independent of the source and target languages used in translation. Apply the selected pack to the window, settings, tray, pickers, and detected-language label.

Use Hy-MT3-7B Q8_0 for the default Standard profile and Hy-MT3-1.8B Q4_K_M for Lightweight. The GUI stores the profile preference and passes it to the service on startup. The service resolves the selected model under `models`, reports profile and readiness through its existing status endpoints, and keeps the Google v3 translation request format for both profiles. Accept model switches while running and bind each admitted request atomically to a model, including the requests still in the inference queue. Drain the old model's work before unloading it and loading the new model. Requests waiting for the new model keep their existing deadlines. Keep the same API listener throughout the switch. Verify graceful completion and forced cancellation during a switch, plus a readable error for a missing model file.

The Windows [activation checks](artifacts/verification/live-model-switch/activation.md) cover launching again from another directory while the first window is hidden and warm concurrent launches. The [service acceptance checks](artifacts/verification/live-model-switch/service-acceptance.md) cover request routing, shutdown, and failure handling across live model switches.

In the RTX 3090 comparison, 180 English sentences were submitted as 60 requests with up to 16 clients. Standard processed 18.77 sentences per second and used about 12.5 GiB of additional VRAM after startup. Lightweight processed 40.30 sentences per second and used about 3.6 GiB. In a separate 12-case multilingual smoke check, the lightweight profile mistranslated the timing in one Vietnamese example. [Model comparison data](artifacts/verification/model-profiles/profile-comparison.json)
