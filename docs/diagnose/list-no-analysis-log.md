# 診斷日誌：讀取資料夾後不會自動分析

> 使用 `/diagnose` 技能，邊診斷邊記錄。日期：2026-05-31

## 症狀（使用者回報）

- **輸入**：在 Chat 分頁輸入「可以 讀取 App資料夾內的程式嗎」
- **實際**：系統只顯示一個 SYSTEM 泡泡：
  ```
  [FILE COMMAND RESULT]
  [OK] list App
  App.csproj
  bin\
  obj\
  Program.cs
  ```
  之後**沒有任何 AI 分析泡泡**，工作流直接停止。
- **期望**：「在讀取完成時，都要可以分析」——列出/讀取資料夾完成後，應接著由模型產生分析（說明結構、主要問題、下一步建議）。

對照：讀取**單一檔案**時會出現 `[AI ANALYSIS]` 分析泡泡，列出**資料夾**時不會。

---

## 第一階段 — 回饋迴圈

- 觸發 Bug 的決策是純字串判斷，但目前內聯在 6400 行、與 UI/Ollama 緊耦合的 `ChatViewModel` 裡，沒有現成接縫。
- 建立接縫：把「工具結果是否應觸發分析」抽成 `OllamaModelCreator.Core` 的純函式，於 `OllamaModelCreator.Tests`（xUnit）斷言。
- 基準：`dotnet test` → 40 passed / ~87ms。**快速、確定性**，可作為迴圈訊號。

## 第二階段 — 重現

- 分析觸發閘門在三處，判斷條件都是字串 `"[OK] read "`：
  - [ChatViewModel.cs:1671](../../ViewModels/ChatViewModel.cs#L1671)（直接讀取路徑）
  - [ChatViewModel.cs:3478](../../ViewModels/ChatViewModel.cs#L3478)（file-command 管線，截圖走的路徑）
  - [ChatViewModel.cs:3735](../../ViewModels/ChatViewModel.cs#L3735)（MCP 多輪工作流的讀取分支）
- 資料夾列出產生的是 `"[OK] list "`（[ChatViewModel.cs:5801-5803](../../ViewModels/ChatViewModel.cs#L5801)、`McpFilesystemServer.ListDirectory`）。
- 因 `"[OK] list "` 永遠不含子字串 `"[OK] read "`，`RunReadAnalysisAsync` 從未被呼叫 → 無分析泡泡。症狀完全吻合。

## 第三階段 — 假說（排名）

1. **（最強）觸發閘門只比對 `"[OK] read "`，未涵蓋 `"[OK] list "`。**
   預測：把 `"[OK] list "` 納入閘門後，列出資料夾即會觸發分析。
2. 模型把 num_predict 耗在 `<think>`，導致分析為空。
   反證：若如此，畫面會出現空的 assistant 泡泡或 `[AI ANALYSIS][ERR]`／`[SKIP]` 訊息；實際**完全沒有** assistant 泡泡 → 分析根本沒被呼叫。排除。
3. 意圖被分類為「一般對話」，未跑檔案工具。
   反證：畫面已出現 `[FILE COMMAND RESULT]`，工具確實執行了。排除。
4. 呼叫端 `continueAfterRead=false`。
   即使為 true，`"[OK] list "` 仍不過閘門 → 由 H1 支配。

→ H1 為根因。

## 第四階段 — 埋點

不需動態埋點：根因是靜態字串條件，三處呼叫端與產生端字面值已可直接比對確認。

## 第五階段 — 修復 + 回歸測試

- 接縫：新增 `OllamaModelCreator.Core.ToolResultClassifier.ShouldAnalyzeAfterToolResult(string)`，
  對 `"[OK] read "` 或 `"[OK] list "`（忽略大小寫）回傳 true。
- 先寫失敗測試（`ToolResultClassifierTests`）→ 觀察紅 → 套用修復 → 觀察綠。
- 將三處內聯 `Contains("[OK] read ")` 改用新述詞，行為一致（「讀取/列出完成都能分析」）。

**觀察到的結果：**

- 先把述詞暫時改回舊行為（只比對 `[OK] read `）→ `DirectoryListing_TriggersAnalysis`、`EmptyDirectoryListing_TriggersAnalysis` **失敗（紅）**，精準釘住 Bug。
- 還原修復（加入 `[OK] list `）→ 7 個述詞測試全綠。
- 三處呼叫端改用 `ToolResultClassifier.ShouldAnalyzeAfterToolResult(...)`。
- 另外兩處 `[OK] read ` 比對（[ChatViewModel.cs:5450](../../ViewModels/ChatViewModel.cs#L5450) 修改前重讀、[ChatViewModel.cs:5462](../../ViewModels/ChatViewModel.cs#L5462) 標記已讀）**刻意不動**——它們是「改檔前需先讀檔」的追蹤，列出資料夾不應計入。

## 第六階段 — 清理 + 事後分析

- `dotnet test` → **47 passed / 0 failed**（原 40 + 新 7）。
- `dotnet build OllamaModelCreator.csproj` → **0 警告 / 0 錯誤**。
- 無 `[DEBUG-]` 埋點、無臨時原型。
- **預防**：相同的觸發判斷被複製貼上三份且各自內聯字串，是這類「漏掉一種結果型別」Bug 的溫床。已集中到 Core 單一述詞；後續若要納入 `grep`/`find` 等結果型別，只需改一處並加測試。屬可移交 `/improve-codebase-architecture` 的訊號（ChatViewModel 過大、重複的工作流判斷散落各處）。
