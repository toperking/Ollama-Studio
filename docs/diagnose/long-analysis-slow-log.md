# 診斷日誌：問「如何修 xxx.cs」時回應很長、卡很久

> 使用 `/diagnose`。日期：2026-05-31。**狀態：確認非 hang；找到三個促因（含一個死碼）；修法有產品取捨，待使用者選擇。**

## 症狀（截圖）

- 使用者：「哪Untitled1.cs 如何 在修化」
- assistant **正在串流**一大段「深度分析與修復方案」＋**整支檔案的 csharp 改寫**，底部 generating。
- 使用者：「又卡了」。

## 與前次 hang 的區別（重要）

截圖顯示 assistant **持續吐出可見內容** → 這**不是**先前「空泡泡無限卡」的 `EndOfStream` hang（已修）。這是**輸出太長 → 生成很慢**，看起來像卡。

## 路由（已確認，純程式事實）

「如何…修化」含「如何」→ [`IsHowToQuestion`](../../ViewModels/ChatViewModel.cs#L2330) = true：

- 使 [`IsModifyRequest`](../../ViewModels/ChatViewModel.cs#L2283)/[`IsCodeModifyRequest`](../../ViewModels/ChatViewModel.cs#L2308) 提前回 false（修改路徑被跳過）。
- [`ClassifyIntentByKeywords`](../../ViewModels/ChatViewModel.cs#L2941) 在修復/修改關鍵字**之前**先判 how-to → 標為 **「一般對話」**。
- → `workspaceWorkflow = false` → 走**主聊天串流**（[L1340](../../ViewModels/ChatViewModel.cs#L1340)）。

## 三個促因

1. **死碼：`BuildConversationalSystemPrompt` 從未被呼叫。**
   [`BuildChatMessagesForPayload`](../../ViewModels/ChatViewModel.cs#L2802) 只在 `workspaceWorkflow` 時加 system prompt；一般對話**完全不加 system prompt**。那段寫好的「Reply briefly／不要輸出 code fence」**根本沒送進模型**（grep 全檔僅定義處一個引用）。→ 模型對長度與格式毫無約束。
2. **`num_predict = 32768`**（[`BuildOllamaOptions`](../../ViewModels/ChatViewModel.cs#L2853)）——超大上限，允許模型一路寫很長。
3. **整支檔案在 history 裡。** 先前用 UseCodeInChat 把整份 Halcon 程式塞進對話（回應稱「您提供的程式碼」）。模型於是**整檔重貼＋逐處改寫**，動輒數千 token。

→ 綜合：無 system 約束 + 32768 預算 + 整檔上下文 → 模型產出超長「深度分析＋完整改寫」→ 本地模型生成數千 token 很慢 ≈「卡」。會進展、最終會結束（或撞 32768 上限、或 120s 逾時後乾淨報錯——拜前次 hang 修復所賜）。

## 第三階段 — 假說（排名）

1. **（最可能）合法的超長生成**：無 brevity 約束 + 整檔重寫 + 32768 預算。
   預測：最終會完成；加「只說怎麼改、給 patch 片段、別重貼整檔」的 system 約束、或把 num_predict 降到數千，會大幅變快。
2. 小模型重複迴圈，寫到 32768 才停。預測：輸出含重複段落。
3. 超過 120s → 走前次修復後的乾淨逾時報錯（非無限）。預測：約 120s 後出現 `[ERROR]`。

## 回饋迴圈限制

「模型輸出多長」是模型相依，此環境無法確定性重現。可確定性驗證的是**死碼事實**（一般對話無 system prompt）。

## 修法選項（有產品取捨，待選）

- A. 把一般對話的 system prompt 接上，但**為含檔案/程式情境改寫**：要求「先簡短說明、只給需要改動的片段、除非使用者要求否則不要重貼整檔」，允許必要的 code fence（現有死碼禁止 code fence，對程式問題是錯的）。
- B. 降低/分級 `num_predict`（聊天用較小、明確要求完整檔案時才放大）。風險：可能截斷使用者真的想要的長程式。
- C. 修路由：「如何修 xxx.cs」這種**帶檔名的 how-to** 應視為程式修改/分析意圖，而非一般對話。
- D. 加進度回饋（token 計時/數量），長生成時不顯得當掉。

## 已實作（使用者選擇：D. 進度回饋）

使用者選擇**只加進度回饋**（不縮短輸出、不改 num_predict、不改路由）——保留完整輸出，只讓長生成看得出在動。

- 新增 [`ReportStreamingProgress`](../../ViewModels/ChatViewModel.cs)（節流 400ms，用 `UpdateBeginUI` 非阻塞更新 `StatusText`）：首個可見 token 前顯示「思考中… Ns · X 字」（thinking 字數），之後顯示「生成中… Ns · X 字」（可見字數）。
- 接入三個會串流到 assistant 泡泡的路徑：主聊天（[L1371](../../ViewModels/ChatViewModel.cs#L1371)）、讀取分析 `StreamReadAnalysisAsync`（[L1881](../../ViewModels/ChatViewModel.cs#L1881)）、`SendAutomaticFollowupAsync`（[L4926](../../ViewModels/ChatViewModel.cs#L4926)）。
- 三者結束後都會把 `StatusText` 設回 `READY`/`ERROR`，進度字串不會卡住。
- `build` 0 警告 / 0 錯誤；`test` 63 passed。

**驗證限制**：進度數字的實際跳動需開 app + Ollama 實機觀察；無 UI 串流的單元測試接縫（節流邏輯是時間相依的 UI 更新）。

**未採用（使用者未選，保留為後續選項）**：A 接上程式版 system prompt、B 降 num_predict、C 修「帶檔名 how-to」路由。死碼 `BuildConversationalSystemPrompt` 仍未接線——獨立問題，待議。
