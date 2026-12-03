# 回归 / 实测程序索引

> 最后更新：2026-12-03（v2.53）
> 全部程序用相对 `ProjectReference` 指向 `../../src/`，换机器可直接跑。
> 复跑方式：进入子目录执行 `dotnet run -c Release`。
> **这些程序只在临时目录里写文件并自动清理，不会碰真实共享目录或回收站。**

## 一、五套回归（每次改代码都要全跑）

| 套件 | 断言数 | 守什么 | 当前结果 |
|---|---|---|---|
| `shadowtest/` | 5 | **核心不变量**：影子 FileId 身份、恢复文件名不带时间戳、排除目录、路径边界 | 5/5 |
| `v250-verify/` | 25 | **结构性**：长路径建链、回收失败保留影子、按目录对账、断点续扫、恢复协议、配置迁移 | 25/25 |
| `v251-verify/` | 8 | **精确性**：同名重建（属性相同）、稳态补建计数、>260 字符建链、回收失败保留影子 | 8/8 |
| `v252-verify/` | 12 | **FileId 解析 + 排除项边界**：703 文件与系统 API 逐项比对（中文名/长名/多批次）、快路径下同名重建、排除项三个位置维度（祖先/共享根自身/之内） | 12/12 |
| `exclude-verify/` | 9 | **排除项边界对照**：祖先段、共享根自身、之内、文件名段、尾部分隔符、多段排除、防自指 | 9/9 |

合计 **59 项**。任何一项 FAIL 都不要合并。

一键全跑（在 `audit/` 下）：

```powershell
pwsh -NoProfile -Command "foreach ($d in 'shadowtest','v250-verify','v251-verify','v252-verify','exclude-verify') { Write-Host \"=== $d ===\"; Push-Location $d; dotnet run -c Release | Select-Object -Last 3; Pop-Location }"
```

## 二、三个探针（审计取证用，不是回归）

| 目录 | 用途 |
|---|---|
| `pinvoke/` | 读 PE/CLI 元数据，参数是 dll 路径。历史上用于检查 Obfuscar 混淆后 P/Invoke 的 EntryPoint 是否保留；**v2.49 起项目已去混淆**，此工具仅作留档 |
| `fsw/` | 逐级实测 `FileSystemWatcher.InternalBufferSize` 4KB~64MB 能否构造（结论：本地 NTFS 全部可用） |
| `gridtest/` | 复现 WinForms 虚拟模式 + 隐藏列取值行为（结论：访问 `CellValueNeeded` 时会即时触发） |

## 三、各套件的来历（为什么是这几套）

- `shadowtest` 最初用于**实证缺陷**（证明影子身份不校验会回收旧数据），v2.45 修复后改写成回归。
- `v250-verify` 由第三方独立复核编写，覆盖它修的两个 P0 与流式对账重写。
- `v251-verify` 由原作者在合并审查时编写，专门守住「属性快路径会绕过 FileId 校验」这一回归，以及稳态计数不虚高。
- `v252-verify` 由原作者编写，验证 `FILE_ID_BOTH_DIR_INFO` 的 P/Invoke 偏移；v2.53 扩充了排除项三个位置维度。
- `exclude-verify` 由第三方 v2.52b 复核编写，用同一份测试代码对照「未修复版 / 修复版」，9 项边界全过。

## 四、注意

- `v250-verify` 的临时目录默认 `%TEMP%\SMBRecycleBin_v250_verify`，可用环境变量 `SMBVERIFY_DIR` 改到别处。
- **测试目录别放在系统 `Temp` 下做排除项相关用例之外的事**：v2.52 那次正是「测试目录在 `AppData\Local\Temp`、排除项恰好叫 `Temp`」意外撞出了祖先段误伤的旧 bug。现在 `v252-verify` 已显式覆盖这个场景，是刻意保留的边界用例。
- 全部套件用相对路径引用 `src/`，不存在旧的绝对 `HintPath` 问题（v2.51 已修）。
