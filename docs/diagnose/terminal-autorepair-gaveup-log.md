# 診斷日誌：終端機自動修復「AI 沒有產生可執行的修正」就放棄

> 使用 `/diagnose`。日期：2026-05-31。**狀態：第一階段——確認程式路徑完成；「為何空回應」屬模型相依，列出排名假說，待量測。**

## 症狀（截圖）

- `dotnet restore` → EXIT 0；`dotnet run` → EXIT 1
- 建置錯誤：`CS0234 命名空間 'Microsoft' 中沒有 'Markdown'`（App\Program.cs 第 3、4 行，幻覺 using）
- 自動修復流程顯示：「執行結果仍有錯誤，但 **AI 沒有產生可執行的修正**。請確認錯誤訊息或補充目標檔案後再試一次。」

## 程式路徑（已確認）

[`ContinueAfterTerminalFailureAsync`](../../ViewModels/ChatViewModel.cs#L570) 自動修復迴圈（最多 `MaxTerminalAutoRepairRounds=4` 輪）：

1. 呼叫 [`AskModelForTerminalFailureActionsAsync`](../../ViewModels/ChatViewModel.cs#L702) 要模型產生修正用的 file-command。
2. **若 `response` 為空/空白 → 立刻顯示該放棄訊息並 return**（[L583-590](../../ViewModels/ChatViewModel.cs#L583)）。

→ 該訊息的真正觸發條件是：**模型回了空字串**，而非「AI 判斷無法修」。訊息文字具誤導性。

## 「為何空回應」——排名假說

`AskModelForTerminalFailureActionsAsync` 的設定：`stream=false`、`think=false`、**`num_predict = McpActionResponseLimit = 700`**（[L735/L4301](../../ViewModels/ChatViewModel.cs#L4301)）、45s timeout；回傳前做 `StripThinkTags(content)`（[L752](../../ViewModels/ChatViewModel.cs#L752)）。提示詞（[L702-727](../../ViewModels/ChatViewModel.cs#L702)）**未注入 `/no_think`**。

1. **（最可能）推理模型把 700-token 預算耗在 `<think>`。** 許多推理模型（qwen3、deepseek-r1）只認提示裡的 `/no_think`，光靠 API `think=false` 不一定停止思考。思考塞滿 700 tokens → `StripThinkTags` 把（常未閉合的）think 區塊清掉 → **空字串** → 放棄。
   - 反證/預測：在提示開頭加 `/no_think`（與 [L1778](../../ViewModels/ChatViewModel.cs#L1778) 等讀取分析路徑一致），或把 num_predict 提到數千，空回應應大幅減少。
   - 佐證：本檔自身註解（[L26-32](../../ViewModels/ChatViewModel.cs#L26)、[L4892-4894](../../ViewModels/ChatViewModel.cs#L4892)）已記錄同一反模式。
2. **45s 逾時回 `""`。** 冷載入大模型時 `AskModel...` 取消 → 回空 → 同一放棄分支（[L755-758](../../ViewModels/ChatViewModel.cs#L755)）。與 H1 在程式上不可區分（都走空字串）。
3. **700 token 裝不下完整檔案改寫。** 提示要求 create/write 必須含**完整檔案內容**；若模型想重寫 Program.cs，700 tokens 會截斷，可能無有效 file-command。
4. （較不可能）模型真的判斷無法修 → 但那會走 [L592-595](../../ViewModels/ChatViewModel.cs#L592)（有 response 但無 file-command）顯示模型自己的話，不是這條放棄訊息。

→ 本案的實際 build error（移掉幻覺的 `using Microsoft.Markdown;`）其實**很好修**；放棄是因為**拿到空回應**，屬 false negative。

## 架構訊號（第三次同根）

這是同一反模式第三次出現（前兩次：聊天無進度、串流 hang 已修）：**小 num_predict + 無 `/no_think` + 推理模型 → 空可見回應**，但各呼叫點各自處理、訊息不一致。屬可移交 `/improve-codebase-architecture`。

## 回饋迴圈限制 / 需要量測

「空回應」需 Ollama + 推理模型才會發生，此環境無法確定性重現。要確認 H1 vs H2，需要：
- 用的是哪個模型？是否推理型？
- 放棄是**秒回**（→ H1 思考截斷/空內容）還是**約 45s 後**才放棄（→ H2 逾時）？
- 是否允許加 `[DEBUG-repair]` 埋點，記錄原始 `content`（StripThinkTags 前）長度與是否含 `<think>`？

## 後續：同根在「成功路徑」再現（執行完的判斷卡很久）

使用者另一截圖：`dotnet run` EXIT 0（Hello world）成功後，**執行後判斷**步驟卡在 generating、assistant 泡泡空白很久。

- 路徑：[`ReviewTerminalResultAsync`](../../ViewModels/ChatViewModel.cs#L765) → [`SendAutomaticFollowupAsync`](../../ViewModels/ChatViewModel.cs#L4863)。
- 此方法的 `EndOfStream` hang 已於前次修復（改用 `NdjsonStreamReader`）。
- 但 payload `think=false` 卻**未在提示加 `/no_think`**（[L4887](../../ViewModels/ChatViewModel.cs#L4887)），且 `num_predict=32768`，又**沒讀 `thinking` 欄位**顯示。→ 推理模型對「判斷成功與否」這種小任務**隱形思考**很久才吐第一個可見字 → 空泡泡 + generating 卡很久。同一反模式。

## 修復（已套用）

對齊既有可運作路徑（讀取分析 [L1778](../../ViewModels/ChatViewModel.cs#L1778)/[L1831](../../ViewModels/ChatViewModel.cs#L1831) 早已 `think=false` + `/no_think`）：

- [`SendAutomaticFollowupAsync`](../../ViewModels/ChatViewModel.cs#L4887) 系統提示開頭加 `/no_think`（落實 [L4892](../../ViewModels/ChatViewModel.cs#L4892) 註解的本意）。
- [`AskModelForTerminalFailureActionsAsync`](../../ViewModels/ChatViewModel.cs#L709) 系統提示開頭加 `/no_think`（解前述「空回應就放棄」H1）。
- `build OllamaModelCreator.csproj` → 0 警告 / 0 錯誤；`test` → 50 passed。

**驗證限制**：`/no_think` 對活模型的效果需 Ollama + 推理模型實機確認；無單元測試接縫（純提示字串）。低風險：對非推理模型無作用，對推理模型才停止思考，與既有可運作路徑一致。

**仍未做（建議）**：①「空回應/逾時」與「模型表示無法修」分開報訊息，避免「AI 沒有產生可執行的修正」誤導；② 等待期間的進度回饋（讀 `thinking` 或計時器）。屬功能增強。
