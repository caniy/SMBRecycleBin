# SMBRecycleBin

[English](README.md) | **简体中文**

> 为 SMB 共享目录提供文件级回收站 —— 让"通过网上邻居删除的文件"仍然可以恢复。

Windows 的回收站对**本地直接删除**有效，但通过 SMB 共享删除的文件**不会进入回收站**（这是 by design，不是 bug）。在文件服务器上，这意味着任何一次误删都是永久丢失。

SMBRecycleBin 用一个 Windows 服务为共享目录中的每个文件建立 **NTFS 硬链接影子**。文件被删除后，数据仍然通过影子存活，服务把影子移入回收站目录，再由 GUI 列出、检索、恢复。

```
共享目录 (ShareRoot)              影子目录 (ShadowRoot)            回收站 (RecycleRoot)
├── 项目/                        ├── 项目/                       ├── 项目/
│   ├── a.docx   ──硬链接──▶      │   ├── a.docx   ──删除后移动──▶  │   ├── a.20261203_101010.docx
│   └── b.psd    ──硬链接──▶      │   └── b.psd                     │   └── b.20261203_101020.psd
```

硬链接与原件共享同一份数据块，**影子不额外占用磁盘空间**（只增加 MFT 引用计数与目录项）。

## 界面

![SMBRecycleBin 主界面](docs/screenshot-main.png)

> 截图取自干净环境（尚未配置共享、服务未安装），因此共享列表与文件列表为空；正式部署后两个列表会显示共享目录与回收站条目。

---

## 能力边界（请先读这一节）

这类工具最危险的失效方式是"看起来在保护，其实没有"。所以先把边界说清楚：

| 场景 | 结果 |
|---|---|
| 误删单个文件 | ✅ 能恢复，影子独立存在 |
| 误删整个目录 | ✅ 能恢复，子项影子由周期对账补齐（最长一个对账周期） |
| 文件被**覆盖写**后想找回旧版本 | ❌ **不能**。硬链接与原件共享数据块，影子同步变成新内容 |
| 勒索病毒**就地加密** | ❌ **不能**。影子随原件一起变密文 |
| 同名文件重建后删除 | ✅ 能正确回收**新**文件（FileId 精确校验） |

**本工具防"误删除"，不防"勒索加密"，也不提供历史版本。** 真正的防线仍然应该是离线/不可变备份（轮换硬盘、VSS 卷影副本、备份软件）。

---

## 三条硬约束

1. **仅支持 NTFS**。影子依赖 `CreateHardLinkW`，微软文档明确该 API *"is only supported on the NTFS file system"*，官方兼容性表标注 ReFS = No。ReFS/FAT32/exFAT 上建链会全部失败。
2. **`ExcludeDirectories` 是"相对共享根的目录段序列"**。它不匹配文件名段、不匹配共享根之外的祖先目录，写绝对路径不生效。例：`Temp` 会排除 `<共享根>\...\Temp\`，但不会因为共享根叫 `D:\Temp\Share` 就把整个共享排除掉。
3. **变更排除规则不会清理旧影子**。原文件仍在时，旧影子留为孤儿（不占数据空间，只占 MFT 条目）；原文件已删时正常进回收站。要回收空间需停止服务、手工清理 `ShadowRoot` 后对账一次。

---

## 它怎么工作

三层防护：

| 层 | 组件 | 作用 |
|---|---|---|
| 实时 | `FileSystemWatcher` | 监听创建/删除/改名，从事件队列实时处理 |
| 兜底 | `PeriodicSyncScanner` | 周期全量对账，补上缓冲区溢出等丢失的事件，**按目录对流式比对**，支持断点续扫 |
| 回收 | `RecycleBinManager` | 保留期/容量清理、恢复 |

几个关键设计：

- **FileId 精确校验**：影子是否"就是当前这个文件"，比对 NTFS 文件引用号而不是长度/时间戳。同名文件重建时，属性可能完全相同，但 FileId 不同 —— 只靠属性会回收错数据。
- **目录枚举带 FileId**：对账时用 `GetFileInformationByHandleEx(FileIdBothDirectoryInfo)`，一次目录枚举就把该层所有文件的 FileId 带回来，每目录 2 个句柄，而不是每文件 2 个。
- **长路径**：所有 `CreateHardLinkW` 调用显式套 `\\?\` 前缀。裸 Win32 调用不认 .NET 的长路径支持，超过 260 字符会静默失败。
- **回收失败不删影子**：磁盘满/权限不足时影子原样保留，等下一轮重试。绝不因为"回收失败"就把唯一副本删掉。

---

## 快速开始

### 要求

- Windows 10 / Windows Server 2016 或更高
- .NET 8 Desktop Runtime
- 共享目录所在卷必须是 **NTFS**
- 服务需要管理员权限安装

### 安装

```powershell
# 1. 发布或下载 Release 中的 SMBRecycleBin.Gui.exe
# 2. 以管理员身份运行 GUI，点击「+ 添加共享」选择目录
# 3. 点击「安装服务」，服务会随系统启动
```

> **首次运行会看到 SmartScreen 提示。** 本版本未做代码签名，Windows 会显示「Windows 已保护你的电脑」——点「更多信息」→「仍要运行」即可。签名证书需另外购买，不影响任何功能。
配置和数据位于 `%ProgramData%\SMBRecycleBin\`：

```
appsettings.json      共享配置（GUI 修改，服务热加载）
recycle_index.db      SQLite 索引（缓存层，可删可重建）
sync_cursor_*.json    对账断点游标
sync_status.json      对账进度（GUI 读取）
logs\                 按天滚动，保留 30 份
```

### 配置文件示例

```json
{
  "Shares": [
    {
      "Name": "项目共享",
      "ShareRoot": "D:\\Share",
      "ShadowRoot": "D:\\ShadowIndex\\项目",
      "RecycleRoot": "D:\\RecycleBin\\项目",
      "ExcludePatterns": ["~$*", "*.tmp", "Thumbs.db", "desktop.ini"],
      "ExcludeDirectories": ["$RECYCLE.BIN", "System Volume Information"],
      "MaxFileSizeMB": 0,
      "RetentionDays": 0,
      "MaxCapacityGB": 0,
      "Enabled": true
    }
  ],
  "Monitor": {
    "BufferSizeKB": 65536,
    "SyncIntervalMinutes": 15
  }
}
```

`0` 表示不限制：`RetentionDays=0` 永久保留，`MaxCapacityGB=0` 无限容量，`MaxFileSizeMB=0` 不限文件大小。

> `ShareRoot` / `ShadowRoot` / `RecycleRoot` 必须在**同一卷**上（硬链接的硬性要求）。

---

## 构建

```powershell
dotnet build SMBRecycleBin.sln -c Release

# 单文件发布（框架依赖，约 4 MB）
dotnet publish src\SMBRecycleBin.Gui -c Release -r win-x64 -o publish
```

---

## 验证

`audit/` 下是可复跑的验证程序，覆盖核心不变量与已知缺陷的回归：

```powershell
cd audit\shadowtest      && dotnet run -c Release   # 核心不变量
cd audit\v250-verify     && dotnet run -c Release   # 对账/游标/配置/恢复协议
cd audit\v251-verify     && dotnet run -c Release   # 精确性（同名重建）
cd audit\v252-verify     && dotnet run -c Release   # FileId 解析 + 排除项边界
cd audit\exclude-verify  && dotnet run -c Release   # 排除项三个位置维度
```

全部通过为 PASS。这些套件在开发过程中各自抓到过真实缺陷，详见 `audit/README.md`。

---

## 项目结构

```
src/
  SMBRecycleBin.Service/     Windows 服务：监听、影子、对账、回收
  SMBRecycleBin.Gui/         WinForms 管理界面 + SQLite 索引
audit/                       可复跑的验证程序
docs/                        架构说明与界面截图
```

---

## 已知限制

- 不提供历史版本（硬链接方案的结构性限制，不是待修 bug）
- 不支持 ReFS / FAT32 / exFAT
- 单文件硬链接上限 1023（NTFS 限制），本工具每文件用 2 个
- GUI 的"清空回收站"会把文件移入 Windows 系统回收站，大容量回收站会短暂占用双份空间
- 对账一轮的耗时与目录数成正比；千万文件以上的卷建议调大 `SyncIntervalMinutes`

---

## 许可证

**GNU General Public License v3.0 or later（GPL-3.0-or-later）**

```
Copyright (C) 2026 tang

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
```

完整条款见 [LICENSE](LICENSE)。

**它意味着什么**（非法律意见）：

| 你可以 | 你需要 |
|---|---|
| 自由使用、修改、再分发 | 分发修改版时必须**同样以 GPL-3.0 开源**，保留版权声明 |
| 在公司内部部署（不对外分发） | 内部使用不产生额外义务 |
| 收费分发（GPL 不禁止卖软件） | 随二进制提供完整对应源码（本仓库即是） |
| 用于商业环境 | 不能把衍生作品闭源发行 |

一句话：**可以商用，但不能"改改就闭源卖"**。这正是选 GPL 而不是 MIT 的原因。

依赖许可：Serilog（Apache-2.0）、Microsoft.Data.Sqlite / Microsoft.Extensions.*（MIT）—— 均与 GPL-3.0 兼容。

---

## 致谢

本项目的实现由 **DeepSeek-V4.1-Flash** 与 **Hy4** 协作生成；
需求定义、架构取舍、能力边界划定、多轮实测验收由项目维护者完成。

> 版权归属说明：版权行写的是项目维护者（自然人或其账号）。大模型不是法律主体，不能持有版权，因此致谢放在此处而非版权行 —— 这样既承认了模型的实际贡献，也让权利主张站得住。



