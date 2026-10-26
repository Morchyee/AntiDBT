# antiDBT Phase 5.6: 全量回归与性能基准验证报告 (REGRESSION-RESULTS)

**测试人员**：QA 负责人 / 性能工程师 / 独立代码审查员  
**测试分支**：`experiment/phase5.6-independent-fixes`  
**测试平台**：Windows 11 / .NET 10.0.13 / 28 逻辑核心  
**测试原则**：零真实网络调用、零收费 API 产生、全量离线自动化验证  

---

## 一、全仓 9 套测试工程全量回归汇总

在本次专项修复实施后，对解决方案下的全部 9 套测试工程进行了逐一执行和严格比对：

| 序号 | 测试工程 | 测试用例数 | 运行耗时 (ms) | 通过率 | 回归状态 | 核心覆盖范围 |
| :---: | :--- | :---: | :---: | :---: | :---: | :--- |
| 1 | `tests/AntiDbt.Core.Tests` | 173 | 24,190 ms | 100% (173/173) | **零回归** | 调度器时序、上下文选择、会话隔离、DisplayGroup |
| 2 | `tests/AntiDbt.Quality.Tests` | 38 | 1,080 ms | 100% (38/38) | **零回归** | WER/CER 标准化、确定性摘要、评测闭环 |
| 3 | `tests/AntiDbt.Providers.Tests` | 50 | 7,367 ms | 100% (50/50) | **零回归** | DeepL/Azure/Groq 协议、限流、断网与槽位 |
| 4 | `tests/AntiDbt.Windows.Tests` | 23 | 866 ms | 100% (23/23) | **零回归** | 音频重采样、DPAPI 凭据加密、设置回滚 |
| 5 | `tests/AntiDbt.Providers.Multi.Tests` | 86 | 7,393 ms | 100% (86/86) | **零回归** | 路由降级、熔断器、故障转移与权重调度 |
| 6 | `tests/AntiDbt.Language.Tests` | 78 | 4,628 ms | 100% (78/78) | **零回归** | 语言代码映射、多语种别名、无网络同语种直通 |
| 7 | `tests/AntiDbt.Domestic.Tests` | 74 | 5,493 ms | 100% (74/74) | **零回归** | 字节火山/百度/阿里/腾讯国内接口与签名规范 |
| 8 | `tests/AntiDbt.CloudSpeech.Tests` | 36 | 826 ms | 100% (36/36) | **零回归** | 云端语音协议防真、EOF 流排空、异常展开 |
| 9 | `tests/AntiDbt.IndependentAcceptance` | 12 | 9,621 ms | 100% (12/12) | **全部通过** | 独立验收极限测试、TOCTOU、篡改与内存预算 |
| **合计** | **全仓 9 套工程全量测试** | **570** | **61,464 ms** | **100% (570/570)** | **全量通过** | **无任何功能回退或性能劣化** |

---

## 二、质量评测合成语料库确定性一致性验证

执行命令：
```powershell
dotnet run --project tests/AntiDbt.Quality/AntiDbt.Quality.csproj -- evaluate tests/AntiDbt.Quality/fixtures/synthetic-corpus.json <temp-output>
```

- **样本数**：8 个标准合成语音/语义事件序列
- **基线确定性摘要**：`af4fb60e0847d7c7a22be344178efc0a84f245276cf0df96a487d358c70774cd`
- **修复后确定性摘要**：`af4fb60e0847d7c7a22be344178efc0a84f245276cf0df96a487d358c70774cd`
- **对比判定**：**完全一致 (Identical)**

> **结论**：对 `StreamingPcmConverter`、`SessionMemory`、`TranslationContext`、`TranslationScheduler` 及 `SubtitleStore` 所做的修复，未导致任何语义分词、标点规整或翻译评估逻辑的偏移。

---

## 三、独立验收性能基准与哈希向量一致性

执行基准测试：
```powershell
dotnet run --project tests/AntiDbt.IndependentAcceptance/AntiDbt.IndependentAcceptance.csproj -- --bench
```

### 1. 核心热路径吞吐与内存分配

| 测试组件 | 操作次数 | 平均耗时 (ms) | 单次耗时 (μs) | 分配字节数 | 稳定性评估 |
| :--- | :---: | :---: | :---: | :---: | :--- |
| **PcmRing** (环形队列压测) | 10,000 | 3.23 ms | 0.32 μs | 39.28 MB | 极速无锁感，9 轮偏差 < 0.5 ms |
| **Converter48kStereo16** (48k 立体声重采样) | 2,000 | 135.81 ms | 67.9 μs | 10.40 MB | 吞吐平稳，无溢出，分配确定 |
| **SubtitleStore2000** (高频更新与排序) | 3,000 | 33.77 ms | 11.2 μs | 1.82 MB | 快速路径短路排序，开销极低 |

### 2. PCM 跨采样率/位宽转换哈希向量完整一致性

针对不同采样率（8000、16000、22050、44100、48000、96000 Hz）与采样位宽（16、24、32 位），计算输出 PCM 的 SHA-256 哈希值，确保前置溢出防御未改变正常音频流的数据准确性：

| 采样率 (Hz) | 位宽 (bits) | 输出长度 (字节) | SHA-256 校验和 | 状态 |
| :---: | :---: | :---: | :--- | :---: |
| 8000 | 16 | 4,004 | `E3C26A0C16A18EE6B72EA1E4E42DD5D43B844123E3FDC05191494346591164CE` | **MATCH** |
| 8000 | 24 | 4,004 | `768E3C0CF63C1A8B1276F9BCA65902F04694C91797C5907F96E5AE138D1378DD` | **MATCH** |
| 8000 | 32 | 4,004 | `4959FFC5A3E018C0216934CE30710673B7B15D6ADA25C404DC42DF728DB0710A` | **MATCH** |
| 16000 | 16 | 2,002 | `E0E46E64DB4550D101E1AA09C7B98224B74D663C1972A357359D47DC3395632E` | **MATCH** |
| 16000 | 24 | 2,002 | `FE3F8C7DE81F737A23F833BD5879CEFB8CC6C25D18513C6642031F88318B2336` | **MATCH** |
| 16000 | 32 | 2,002 | `9EC3A289915CF6B48ED72666334FC53B0422DC4732896B9BEA525FF038696345` | **MATCH** |
| 22050 | 16 | 1,452 | `48DFFB86BF463ABD1D17F6CA6BB16C805EC501300887B2B3EC7F5C8C39174715` | **MATCH** |
| 22050 | 24 | 1,452 | `15610AB7B24BCEDDCDC5D01535C5B6C77BF35A557865D1D44582BAB05DD6DE91` | **MATCH** |
| 22050 | 32 | 1,452 | `00B8E2C53C6F42DEE44D084E100BB428BCFCF8C511DB67BDAA1A877C8E1F3EE8` | **MATCH** |
| 44100 | 16 | 726 | `879DFABFCFC8EE7E04062A234FBC61596C89D93B29D30C4FB497DB11749F7D72` | **MATCH** |
| 44100 | 24 | 726 | `69C61F389E21BEC8F686B6246D0A05F188CF5A9279F9446A9F6271F6118EE0C2` | **MATCH** |
| 44100 | 32 | 726 | `8FC9D06ED871463AC2459488849FE192359BD847844414579C92B0AA8EF4A3E8` | **MATCH** |
| 48000 | 16 | 666 | `1FE923914296BF2F9D48529EC37390D1CCA9798061E7DC643535C65F22B0AD6C` | **MATCH** |
| 48000 | 24 | 666 | `5177AD57481799401D0F96EDF83B4C5A5C8DD88FDFEE7988035DE6B04AFACA88` | **MATCH** |
| 48000 | 32 | 666 | `EFD4C738772F4250DACE60C1E7ADCCEBFDC9375ACF704EADC430B0C83DC257C5` | **MATCH** |
| 96000 | 16 | 332 | `BC295C1EF14E03750AD5BFDB9E5716D1BBEE8FC2D5040B36A3479176BD8CB2F0` | **MATCH** |
| 96000 | 24 | 332 | `4BF6F6331DFBCDAE710A0FDE68DCB314CA427815F1232A227C64AF45065B330F` | **MATCH** |
| 96000 | 32 | 332 | `568396F15A3A57CD69A0829482685DFF4ED1BE73A7EA402FD476CEF523B1D617` | **MATCH** |

---

## 四、回归测试总评

1. **测试用例总数**：由原 558 项增加至 **570 项**。
2. **测试通过率**：**100.0%**（570 项全部通过，0 失败）。
3. **性能基准与哈希一致性**：热路径算法开销未见退化，全部跨平台音频哈希与评测摘要实现确定性匹配。
