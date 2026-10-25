# antiDBT Phase 5.6 T1：评测工具使用与复现指南

**指南编制人**：Antigravity（antiDBT Windows 首席工程师 / 软件架构师 / 质量负责人）  
**编制日期**：2026-10-25  
**工具路径**：[tests/AntiDbt.Quality](file:///e:/AntiDBT-AG/tests/AntiDbt.Quality)  
**适用范围**：语音识别准确率（WER/CER）、智能分句切分评估、多 Provider 翻译比对、延迟时钟分析。

---

## 1. 快速入门与环境要求

### 1.1 系统要求

- **操作系统**：Windows 10 / 11 (x64)
- **.NET SDK**：10.0.402 或更高兼容版本（工作区已通过 [global.json](file:///e:/AntiDBT-AG/global.json) 锁定 `10.0.402`）
- **依赖项**：无任何外部第三方 NuGet 包依赖或 Python 脚本，纯原生 .NET 10 构建。

### 1.2 编译与测试验证

在终端进入项目根目录 `E:\AntiDBT-AG`，执行以下命令验证工具可用性：

```powershell
# 1. 编译评测工具
dotnet build tests/AntiDbt.Quality/AntiDbt.Quality.csproj

# 2. 运行全量 38 项自动化测试
dotnet run --project tests/AntiDbt.Quality.Tests/AntiDbt.Quality.Tests.csproj
```

预期输出应显示 `38/38 passed; 0 failed`，退出码为 `0`。

---

## 2. CLI 命令行使用指南

评测工具的主程序入口为 `tests/AntiDbt.Quality/Program.cs`，提供三个核心子命令：

### 2.1 格式与语义校验 (`validate`)

在正式运行长流程评测前，检查输入语料的 JSON 格式规范、数据预算上限以及逻辑一致性：

```powershell
dotnet run --project tests/AntiDbt.Quality/AntiDbt.Quality.csproj -- validate <INPUT_PATH.json>
```

**示例**：
```powershell
dotnet run --project tests/AntiDbt.Quality/AntiDbt.Quality.csproj -- validate tests/AntiDbt.Quality/fixtures/synthetic-corpus.json
```
**成功输出**：
```text
Valid schema v1: 8 samples. No network executed.
```

### 2.2 离线评测与回放 (`evaluate`)

执行全量离线回放，计算 WER、CER、分句合理性、术语合规度、时间延迟分布以及系统资源消耗，并生成带确定性哈希摘要的结果文件：

```powershell
dotnet run --project tests/AntiDbt.Quality/AntiDbt.Quality.csproj -- evaluate <INPUT.json> <OUTPUT.json> [--revision <GIT_HASH>]
```

**参数说明**：
- `INPUT.json`：评测输入语料文件（最大 16 MiB）。
- `OUTPUT.json`：评测结果输出文件。**注意**：目标文件必须不存在，工具拒绝覆盖已存在的文件以保护评测结果的不可篡改性。
- `--revision <GIT_HASH>`：（可选）指定当前代码版本或提交哈希，记录入运行环境元数据。

**示例**：
```powershell
dotnet run --project tests/AntiDbt.Quality/AntiDbt.Quality.csproj -- evaluate tests/AntiDbt.Quality/fixtures/synthetic-corpus.json output-run-1.json --revision 7b88afa
```
**成功输出**：
```text
Offline evaluation saved; 8 samples; deterministic digest af4fb60e0847d7c7a22be344178efc0a84f245276cf0df96a487d358c70774cd. Real audio/API execution: Not measured.
```

### 2.3 双盲人工评审导出 (`blind`)

为了避免评审人员由于对特定 Provider（如 DeepL、OpenAI 或本地模型）的偏见影响翻译质量判断，可导出脱敏且伪随机打乱候选顺序的数据集：

```powershell
dotnet run --project tests/AntiDbt.Quality/AntiDbt.Quality.csproj -- blind <INPUT.json> <OUTPUT_DIRECTORY>
```

**参数说明**：
- `INPUT.json`：包含同一源句多 Provider 译文的语料文件。
- `OUTPUT_DIRECTORY`：目标输出目录。工具将在该目录下生成两个文件：
  - `blind-review.json`：提供给人工评审者的脱敏评测集，仅包含候选译文 A 与 B，无任何模型名称或 Provider 标识。
  - `blind-key.json`：A/B 真实身份映射表，**必须由评测组织者封存，严禁向评审人员泄露**。

**示例**：
```powershell
dotnet run --project tests/AntiDbt.Quality/AntiDbt.Quality.csproj -- blind tests/AntiDbt.Quality/fixtures/synthetic-corpus.json ./blind-output/
```

---

## 3. 评测语料数据结构（Schema v1）

输入文件为 UTF-8 编码的标准 JSON。顶层结构为 `Corpus`：

```json
{
  "schemaVersion": 1,
  "id": "corpus-identifier-string",
  "samples": [
    {
      "id": "sample-01",
      "tags": ["normalEnglish", "nativeEndpoint"],
      "sourceLanguage": "en",
      "targetLanguage": "zh",
      "provenance": {
        "kind": "synthetic",
        "source": "Description of sample origin",
        "licenseOrConsent": null,
        "capturedUtc": "2026-10-25T00:00:00Z"
      },
      "audio": {
        "relativePath": "audio/clip01.wav",
        "sha256": "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
        "sampleRate": 16000,
        "channels": 1,
        "durationMs": 2300.0
      },
      "referenceTranscript": "Hello world. Good morning.",
      "sentenceEvents": [
        { "text": "Hello world.", "audioEndMs": 1000 },
        { "text": "Good morning.", "audioEndMs": 2300, "nativeEndpoint": true, "inputFinished": true }
      ]
    }
  ]
}
```

### 3.1 核心字段规范

1. **`provenance.kind`（数据证据类型）**：
   - `"synthetic"`：合成或手工编写的测试事件，用于指标测试与逻辑回归。
   - `"recordedAudio"`：真实麦克风或系统捕获音频。强制要求提供 `source` 与 `licenseOrConsent`。
   - `"recordedApi"`：真实外部服务响应录制数据。
2. **`sentenceEvents`（流式增量事件）**：
   - `text`：流式 ASR 当前输出的文本。
   - `audioEndMs`：音频处理终点时间戳（毫秒，必须单调递增且有限）。
   - `trailingSilenceMs`：末尾检测到的连续静音时长。
   - `nativeEndpoint`：Sherpa 原生端点判定标志。
   - `inputFinished`：音频输入结束（EOF）标志。
   - `wordStartsMs`：（可选）词级时间对齐字典（词首字符偏移 -> 音频起始毫秒）。
3. **`boundaries`（人工句子边界标注）**：
   ```json
   "boundaries": {
     "reviewer": "Annotator Name",
     "complete": true,
     "acceptable": [
       { "minAfterWord": 2, "maxAfterWord": 2, "audioEndMs": 1000 }
     ],
     "premature": [
       { "minAfterWord": 1, "maxAfterWord": 1 }
     ]
   }
   ```
4. **`terms`（术语匹配规则）**：
   ```json
   "terms": [
     { "source": "OpenAI", "allowedTargets": ["OpenAI", "开放人工智能"] }
   ]
   ```

---

## 4. 结果确定性验证（Determinism Reproduction）

为了证明评测结果具备独立可复现性，按以下步骤验证 SHA-256 结果摘要一致性：

1. 运行第一次评测并记录摘要：
   ```powershell
   dotnet run --project tests/AntiDbt.Quality/AntiDbt.Quality.csproj -- evaluate tests/AntiDbt.Quality/fixtures/synthetic-corpus.json run-1.json --revision 7b88afa
   ```
2. 运行第二次评测输出至新文件：
   ```powershell
   dotnet run --project tests/AntiDbt.Quality/AntiDbt.Quality.csproj -- evaluate tests/AntiDbt.Quality/fixtures/synthetic-corpus.json run-2.json --revision 7b88afa
   ```
3. 比较两次结果的 `deterministicResultsSha256` 字段：
   ```powershell
   (Get-Content run-1.json -Raw | ConvertFrom-Json).deterministicResultsSha256
   (Get-Content run-2.json -Raw | ConvertFrom-Json).deterministicResultsSha256
   ```
4. **预期基线指纹**：
   `af4fb60e0847d7c7a22be344178efc0a84f245276cf0df96a487d358c70774cd`。两次输出的指纹必须完全相同。

---

## 5. 常见错误与异常排查

评测工具设计为严格的 Fail-Closed（失败即闭合）模式，出现输入违规时返回退出码 `1` 并打印脱敏的错误类型，不暴露原始输入或异常细节：

| 错误类型 | 触发原因 | 解决办法 |
|---|---|---|
| `InvalidDataException` | JSON 结构超标（>16 MiB、>1000 samples、>10000 segments） | 拆分评测语料包为更小的录音片段 |
| `InvalidDataException` | 时间戳非单调递增（`audioEndMs < previous`） | 检查音频时间轴，纠正乱序或倒流的时间记录 |
| `InvalidDataException` | 真实录音数据缺少来源或授权许可 | 补充 `provenance.source` 与 `provenance.licenseOrConsent` |
| `JsonException` | 出现未经定义的额外属性（如拼写错误或携带敏感凭据） | 检查 JSON 字段命名，严格移除未白名单字段 |
| `IOException` | 输出文件或盲评目录已存在 | 指定全新的输出文件路径或清理旧输出目录 |
