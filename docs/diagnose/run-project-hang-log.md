# 診斷日誌：「先跑 這個專案」卡很久

> 使用 `/diagnose` 技能，邊診斷邊記錄。日期：2026-05-31。**狀態：根因已找到並修復（hang）；UX 功能（直接跑、進度回饋）待辦。**

## 關鍵情報（使用者確認）

- 「**永遠卡住不回**」——不是慢，是無限卡住、**不跳逾時錯誤**。
- 這與 chat 串流有 120 秒 `CancellationTokenSource`（[L1354](../../ViewModels/ChatViewModel.cs#L1354)）矛盾：若只是生成慢，應在 120s 中止報錯。無限卡住 + 無錯誤 → 指向特定缺陷。

## 根因（已確認）

四處串流讀取都用 `while (!reader.EndOfStream)`（行 1364 / 1875 / 3910 / 4926）。`EndOfStream` 是**同步阻塞讀取**，**不理會 cancellation token**：

1. `SendAsync(..., ResponseHeadersRead, token)` 在**收到 headers** 即返回。
2. Ollama **模型冷載入**時：headers 已送、body 尚無資料。
3. 進入 `while (!reader.EndOfStream)`，`EndOfStream` 阻塞在 socket 讀取，**無視 token**。
4. 120s token 觸發了，但只有 `ReadLineAsync(token)` 會觀察它——而我們卡在 `while` 條件、根本進不到那行。
5. `ResponseHeadersRead` 之後，`HttpClient.Timeout` 不再保護 body 讀取 → **無限卡住、無逾時例外**。與症狀完全吻合。

（站點 1877 用 `ReadLineAsync().WaitAsync(token)`：只取消 await、不取消底層讀取；站點 4928 連 token 都沒帶。）

## 症狀（使用者回報）

- **輸入**：Chat 分頁輸入「先跑 這個專案」
- **實際**：assistant 泡泡顯示「正在等待模型回應...」+ 底部「generating...」，**卡很久**
- **期望**：能較快得到回應（或至少不要看起來像當掉）

## 第一階段 — 回饋迴圈（⚠️ 無法建立確定性迴圈）

這是**效能/卡頓**問題。要重現「卡很久」需要：
1. 運行中的 Ollama server
2. 已選定且可能是**推理型/大型**模型
3. WPF UI 串流管線

三者在此無頭環境都無法確定性重現，逾時長度也取決於模型與硬體。依 `/diagnose` 規範：**無法建立迴圈時不臆測、先停下說明、向使用者要量測。**

### 可由靜態分析確定的事實（程式路徑）

「先跑 這個專案」在 [SendAsync](../../ViewModels/ChatViewModel.cs#L1249) 的路由：

1. `TryHandleDirectReadRequestAsync` / `TryHandleCreateProjectAsync` → 不符。
2. [`TryHandleDirectTerminalExecutionAsync`](../../ViewModels/ChatViewModel.cs#L454) → **不符**：
   - 正則 [L483](../../ViewModels/ChatViewModel.cs#L483) `^(?:請)?(?:直接)?(?:執行|跑|run)\s+(.+)` 錨在開頭，**「先」前綴**使其不匹配。
   - 即使匹配，跑後面擷取到的是「這個專案」，非允許執行檔（dotnet/go/git/rg），於 [L500](../../ViewModels/ChatViewModel.cs#L500) 被拒。
   - → 「執行此專案」這種自然語言**本來就無法**被自動 `dotnet run`。
3. `_useLegacyFlow = true`（[L264](../../ViewModels/ChatViewModel.cs#L264)），故 SK 路徑跳過。
4. Check / Modify → 多半不符。
5. [`ClassifyIntentAsync`](../../ViewModels/ChatViewModel.cs#L1319)（關鍵字 → 失敗則 nomic-embed-text 嵌入）。
6. 加入 assistant 泡泡＝`AssistantWaitingText`「正在等待模型回應...」（[L1328](../../ViewModels/ChatViewModel.cs#L1328)）。
7. 串流 `/api/chat`（[L1340+](../../ViewModels/ChatViewModel.cs#L1340)），payload：`think=false`、`num_ctx=8192`、**`num_predict=32768`**（[BuildOllamaOptions L2853](../../ViewModels/ChatViewModel.cs#L2853)）。一般對話路徑**不**注入 `/no_think`。
8. 關鍵：**thinking token 被收進隱藏緩衝**（[L1371-1377](../../ViewModels/ChatViewModel.cs#L1371)），只有 *可見* content token 才會用 `QueueAssistantText` 取代等待字串。

## 第三階段 — 假說（排名，依截圖證據）

截圖證據：user+assistant 泡泡**已出現**、顯示「generating...」→ 代表 server 啟動、意圖分類都已過，卡點在 **chat 串流尚未吐出可見 token**。

1. **（最可能）無進度回饋，使正常延遲看起來像當掉。** 推理型模型先輸出大量 thinking，被收進隱藏緩衝，泡泡持續停在「正在等待模型回應...」毫無進度。
   - 預測：顯示 token 數/計時器/或顯示 thinking，或改用非推理模型，即使總時長相近，「卡住感」會消失；且**最終會回應**（非無限當機）。
   - 否證：若超過 120s 觸發 `TimeoutException`（[L1354](../../ViewModels/ChatViewModel.cs#L1354)）→ 是真逾時，非回饋缺口。
2. **冷載入/大模型。** 首次 `/api/chat` 載入權重到記憶體（數十秒～數分）。
   - 預測：第二次相同請求變快；`ollama ps` 顯示載入中；換小模型首 token 明顯變快。
3. **`num_predict=32768` + 模型囉嗦/迴圈。** 生成跑到龐大 token 預算。
   - 預測：把 num_predict 降到 ~2048 大幅縮短最壞時間；回應最終出現時非常長。
4. （較不可能）嵌入分類器冷載入 nomic-embed-text。
   - **被截圖否證**：嵌入在 L1319 跑、泡泡在 L1328 才加；泡泡已出現代表嵌入已完成。
5. （已否證）Ollama server 冷啟動（[`EnsureOllamaServerAsync`](../../ViewModels/ChatViewModel.cs#L1258) 最長 60s）：在使用者泡泡前執行，截圖泡泡已在 → 已過此步。

## 需要使用者提供（解阻塞）

- 選的是哪個**模型**？（推理型如 qwen3 / deepseek-r1？大小？）
- 它**最終會回應**，還是真的永遠卡住 / 跳逾時錯誤？
- 大約卡幾秒？第二次送相同訊息會不會比較快？（區分 H2 冷載入）
- 是否允許我加**臨時計時埋點**（`[DEBUG-run]` 前綴，量 server 啟動／嵌入／首 token／總時長），事後移除？
- 目標是哪個？(a) 讓「跑專案」真的快速執行 `dotnet run`；(b) 讓等待期間有進度回饋、不再看起來當掉；(c) 兩者。

> 使用者回覆：行為＝**永遠卡住不回**；目標＝**兩者都要**。

## 第一階段（修訂）— 回饋迴圈（已建立）

把無法測試的 `EndOfStream` 阻塞抽成 UI-free 的 Core 述詞：
[`NdjsonStreamReader.ReadLinesAsync(TextReader, CancellationToken)`](../../OllamaModelCreator.Core/NdjsonStreamReader.cs)。
測試 [`NdjsonStreamReaderTests`](../../OllamaModelCreator.Tests/NdjsonStreamReaderTests.cs) 用一個「永不返回直到取消」的 `StallingTextReader` 模擬冷載入（headers 已送、body 閒置）。

## 第五階段 — 修復 + 回歸測試

- **紅**：暫時把述詞改成不帶 token 的 `ReadLineAsync()`（重現舊缺陷）→ 取消測試卡住、2s 預算逾時失敗（faithful hang）。
- **綠**：還原為 `ReadLineAsync(cancellationToken)` → 取消測試在 100ms 內拋 `OperationCanceledException` 通過。
- 四處串流站點（1364 / 1875 / 3910 / 4926）改用 `await foreach (var line in NdjsonStreamReader.ReadLinesAsync(reader, timeout.Token))`，移除 `EndOfStream`。
- 站點 4926（SK 路徑）原本**完全沒有逾時**，補上 120s `CancellationTokenSource`。
- 安全性：主流程 `catch (Exception)`（[L1437](../../ViewModels/ChatViewModel.cs#L1437)）已涵蓋 `OperationCanceledException`，故 token 觸發時是「乾淨報錯 + 解鎖輸入」，不是崩潰。無限卡住 → 變成上限 120s 報錯。

## 第六階段 — 清理 + 事後分析

- `dotnet test` → **50 passed / 0 failed**；`dotnet build OllamaModelCreator.csproj` → **0 警告 / 0 錯誤**。
- 無 `[DEBUG-]` 埋點。
- **預防**：`while (!reader.EndOfStream)` 是 .NET 串流的經典反模式（同步阻塞、無視取消）。已集中為單一可測述詞，杜絕複製貼上四份。
- **限制**：此修復解決「無限卡住」。仍**未做**的功能（使用者要的「兩者」）：
  - (a) 把「跑這個專案」這類自然語言路由到實際 `dotnet run`（需設計：如何在工作區定位可執行專案）。
  - (b) 等待期間的即時進度（已收到但隱藏的 thinking token、計時器、或「模型載入中」提示）。目前冷載入仍會等到 120s 才報錯。
  - 兩者屬功能增強，建議移交後續實作（見對話總結）。
