# UsbUp

UsbUp 是一个 Windows 相机卡自动备份工具。它会监听 U 盘、读卡器或相机存储卡插入事件，识别配置允许的卡片，扫描媒体文件，复制到指定 NAS 或本地目录，并通过钉钉发送备份进度和完成通知。

## 功能

- 监听 Windows 盘符插入事件。
- 支持通过卡片标记文件、卷标和卷序列号识别目标卡片。
- 默认扫描 `DCIM` 目录中的照片和视频。
- 根据拍摄时间规划目标目录。
- 使用 SQLite 记录已发现和已同步文件，避免重复复制。
- 支持复制完成后自动弹出或离线磁盘。
- 钉钉通知支持检测、进度、完成结果和是否可以拔出 U 盘。
- 日志按天写入，并自动保留最近 5 天。

## 识别目标卡片

UsbUp 先监听插入的盘符，再判断它是不是候选盘：

- `Removable` 类型的盘会直接作为候选盘。
- `Fixed` 类型的盘需要满足以下任一条件：
  - 根目录存在标记文件，默认是 `USBUP_CARD_ID.txt`。
  - 卷标或卷序列号匹配配置中的允许卡片。

真正开始备份前，UsbUp 会再次识别卡片身份：

1. 优先读取根目录标记文件。
2. 如果标记文件不存在，再匹配卷标和卷序列号。
3. 只有匹配 `AllowedCards` 中配置的卡片，才会进入扫描和同步流程。

标记文件示例：

```text
card_id=nikon-z6
```

## 配置

先生成一份配置文件：

```powershell
UsbUp.exe init-config
```

常用配置项：

```json
{
  "MachineId": "desktop",
  "Cards": {
    "MarkerFile": "USBUP_CARD_ID.txt",
    "AllowedCards": [
      {
        "CardId": "nikon-z6",
        "Name": "NIKON Z 6",
        "VolumeLabel": "NIKON Z 6",
        "VolumeSerial": "5C94A9B6"
      }
    ]
  },
  "Scan": {
    "RootDirectory": "DCIM"
  },
  "Storage": {
    "TargetRoot": "\\\\nas\\photo\\camera",
    "PathPattern": "{yyyy}.{MM}.{dd}"
  },
  "Sync": {
    "VerifyHash": false,
    "EjectAfterSync": true,
    "OfflineDiskAfterEjectFailure": true
  }
}
```

配置说明：

- `MachineId`：通知里显示的机器名。
- `AllowedCards`：允许备份的卡片列表。
- `VolumeLabel`：Windows 读取到的卷标。
- `VolumeSerial`：Windows 卷序列号。
- `RootDirectory`：扫描入口目录，默认 `DCIM`。
- `TargetRoot`：备份目标目录，可以是 NAS UNC 路径。
- `PathPattern`：目标目录规则，支持 `{yyyy}`、`{MM}`、`{dd}`、`{yyyy-MM-dd}`、`{cardId}`、`{cardName}`、`{mediaType}`。
- `EjectAfterSync`：成功备份后自动弹出。
- `OfflineDiskAfterEjectFailure`：弹出失败时尝试把磁盘离线，方便安全拔出。

不要把真实 webhook、密钥、账号密码提交到仓库。仓库只应保存示例配置。

## 常用命令

检查某个盘符是否是允许的卡片：

```powershell
UsbUp.exe check-card F:\ --config appsettings.json
```

扫描媒体文件：

```powershell
UsbUp.exe scan F:\ --config appsettings.json
```

查看备份计划，不实际复制：

```powershell
UsbUp.exe plan F:\ --config appsettings.json
```

立即同步：

```powershell
UsbUp.exe sync F:\ --config appsettings.json
```

监听插卡事件：

```powershell
UsbUp.exe watch --config appsettings.json
```

手动弹出：

```powershell
UsbUp.exe eject F:\ --config appsettings.json
```

## Windows 服务

建议使用管理员 PowerShell 注册服务。

如果备份目标是 NAS，共享路径通常需要使用有网络访问权限的 Windows 账号运行服务：

```powershell
sc.exe create UsbUp binPath= '"C:\UsbUp\UsbUp.exe" service --config "C:\UsbUp\appsettings.json" --name "UsbUp"' start= auto DisplayName= "UsbUp Card Sync" obj= ".\你的用户名" password= "你的密码"
sc.exe description UsbUp "UsbUp watches camera cards and syncs media to NAS."
sc.exe start UsbUp
```

查看状态：

```powershell
sc.exe query UsbUp
```

停止服务：

```powershell
sc.exe stop UsbUp
```

卸载服务：

```powershell
sc.exe stop UsbUp
sc.exe delete UsbUp
```

如果看到 `STATE : 4 RUNNING`，表示服务正在运行。

## 通知

启用钉钉通知后，UsbUp 会发送：

- 检测到相机卡。
- 备份进度。
- 备份完成报告。

完成报告会包含弹出结果：

- `可以安全拔出`：自动弹出或磁盘离线成功。
- `暂不确认，请手动弹出或检查占用`：自动弹出失败，可能仍被资源管理器、照片软件或终端占用。

## 日志

日志默认写入程序数据目录下的 `UsbUp/logs` 子目录，每天一个文件。

日志文件名格式：

```text
yyyy-MM-dd.log
```

程序启动时会自动清理旧日志，只保留最近 5 天。

## 开发和发布

构建：

```powershell
dotnet build src\UsbUp\UsbUp.csproj -c Release
```

发布 Windows x64 单文件版本：

```powershell
dotnet publish src\UsbUp\UsbUp.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist\UsbUp-win-x64
```

发布目录里的真实 `appsettings.json` 通常包含本机路径、NAS 地址、钉钉 webhook 或密钥，应保持在 `.gitignore` 中。

## 故障排查

服务无法启动：

- 用管理员 PowerShell 查看 `sc.exe query UsbUp`。
- 检查 Windows 事件查看器里的 Service Control Manager 和 .NET Runtime 错误。
- 确认服务账号密码正确，并有“作为服务登录”的权限。

可以识别卡片但没有复制：

- 先运行 `plan` 看是否已经存在或没有待复制文件。
- 检查 `Scan.RootDirectory` 是否和卡片目录一致。
- 检查扩展名是否在 `Scan.Extensions` 中。

复制到 NAS 失败：

- 确认服务账号能访问 UNC 路径。
- 不要依赖映射盘符，服务中优先使用 `\\server\share` 形式。
- 用同一个 Windows 账号手动访问目标目录验证权限。

无法自动弹出：

- 关闭资源管理器、照片软件、终端、编辑器等可能占用 U 盘的程序。
- 如果启用了磁盘离线，通知中显示“可以安全拔出”后再拔出。
- 如果通知显示“暂不确认”，请手动弹出或检查占用。
