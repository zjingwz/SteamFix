# SteamFix

专门治**校园网**下 Steam 下载卡死、一直 0 bps、或者动不动弹窗报错 **「无法连接到内容服务器」** 的小工具。

![platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-blue)
![size](https://img.shields.io/badge/binary-23%20KB-brightgreen)
![license](https://img.shields.io/badge/license-MIT-green)

---

## 到底是什么毛病？

如果你在学校连着校园网 / 宿舍 WiFi 下游戏，大概率遇到过这种血压升高的情况：
* 进度条走着走着突然卡死，下载速度直接掉到 `0 bps`
* 报红字错误 **「无法连接到内容服务器」**
* 翻开 Steam 的 `content_log.txt`，里面全在刷 `Update delayed for 300 secs`
* 重启 Steam、重启电脑、换下载节点（什么上海、香港、日本全试了一遍）通通没用，但**一开手机热点立马满速**。

这就说明你的电脑和 Steam 都没坏，锅全在**校园网的 DNS** 上。

### 背后的原因

Steam 下游戏时，请求分片（chunk）会被 CDN 302 重定向到具体的下载节点，比如：
```text
st.dl.eccdnx.com     --302-->  gstore.val.manlaxy.com
dl.steam.clngaa.com  --302-->  dl1.steam.clngaa.com
```

学校机房的 DNS 缓存策略通常都很烂，经常给这些域名解析出一堆**早就过期失效的死 IP**，甚至干脆解析不出来。Steam 比较死心眼，拿到这堆 IP 会挨个去连，每个等 60 秒超时；全部轮询失败就弹窗报错，然后原地发呆 300 秒再重试——于是就彻底卡死了。

我在自己学校实测抓了一组对比数据：

| 域名 | 校园网 DNS 解析结果 | 阿里 DNS (`223.5.5.5`) |
| :--- | :--- | :--- |
| `gstore.val.manlaxy.com` | **0 个 IP**（直接解析失败） | 12 个 |
| `st.dl.eccdnx.com` | 17 个（一半都是死 IP） | 8 个 |
| `xz.pphimalayanrt.com` | 19 个（大部分连不上） | 9 个 |

手动挑一个能通的节点去拉刚才卡死的同一个分片，**1.7 秒就下完了**。资源其实就在那，单纯是学校 DNS 把 Steam 往沟里带了。

## 这个工具干了什么？

网上很多教程让你直接抄一串固定的 IP 填进 `hosts`，但 CDN 节点随时在变，用几天就失效了。这个工具的思路是**每次现测**：

1. 绕开校园网 DNS，直接用阿里 / 腾讯 / 百度 / 114 这几个公共 DNS 查出所有候选节点 IP。
2. **并发测速**：挨个试探端口通不通，再发个 HTTP 请求看能不能正常吐数据（把那些假死、超时的节点全筛掉）。
3. 挑出当前最快的 2 个 IP 写进系统的 `hosts` 文件（修改前会自动帮你把原文件备份好）。
4. 刷新本地 DNS 缓存，顺便问你要不要自动重启 Steam。

因为每次都是现场实测，所以不管你是换了宿舍楼、换了学校，还是过两个月 IP 过期了，重新跑一遍就能重新抓到活的节点。

> 注：虽然我是为了治校园网写的，但如果你家用宽带或者连公共 WiFi 也遇到这种“DNS 抽风给死 IP”的情况，跑一下同样管用。

## 怎么用？

### 1. 直接下成品（推荐）

去右边 [Releases](../../releases/latest) 下个最新的 `SteamFix.exe`，**双击运行**，弹出来的管理员权限窗口点「是」，跟着提示敲回车就行。

* **纯绿色**：总共就 **23 KB**，直接调用 Win10/11 自带的 .NET Framework 4.x，不用装 Python 也不用下运行库。
* **用完即走**：改完 `hosts` 自己就退出了，不会驻留后台占内存。

### 2. 命令行参数

如果你习惯用终端，或者想写进批处理脚本里，也支持这几个参数：

```bat
SteamFix.exe               :: 正常跑一遍（测速 + 写 hosts，需要管理员权限）
SteamFix.exe --dry-run     :: 只测速不改文件，先看看当前网络哪些节点能连上
SteamFix.exe --restore     :: 恢复原状，把写进 hosts 的几行记录删掉
SteamFix.exe --nopause     :: 跑完直接退出，不卡在“按任意键继续”
```

跑 `--dry-run` 出来的效果大概长这样：

```text
第 2 步 / 4  逐个实测哪些节点真的能连上并返回数据 ...
   共 56 个候选, 并发探测中 (最长约 7 秒) ...
   探测完成: 23 / 56 个节点可用。

   实测结果 (只列能连上的):
     [采用] dl.steam.clngaa.com       43.242.156.2     28ms     HTTP 302 正常
     [采用] dl1.steam.clngaa.com      36.99.183.119    43ms     HTTP 200 正常
     [采用] st.dl.eccdnx.com          125.44.162.220   16ms     HTTP 200 正常
     ...
```

## 实际效果

同一台电脑、同一个宿舍网，翻出 Steam 自带的 `logs/content_log.txt` 对比了一下修复前后的数据：

| 指标 | 修复前 | 修复后 |
| :--- | :--- | :--- |
| `st.dl.eccdnx.com` | **0 Bytes, 0.00 Mbps** | **1.87 GB / 331s → 45 Mbps** |
| `dl.steam.clngaa.com` | **0 Bytes, 0.00 Mbps** | 459 MB / 327s → 11 Mbps |
| 分片命中率 | 0 Hits / 满屏 Misses | **6120 Hits / 0 Misses (100%)** |
| 报错日志 | 刷屏 `Failed to issue HTTP request` | **0 条** |
| 瞬时下载速度 | 0.002 ~ 0.013 Mbps | 22 ~ **106 Mbps** |

卡了一下午的 5.6 GB 游戏残余文件，跑完工具后几分钟就拖下来装好了。

## 自己编译

整个项目就 `src\SteamFix.cs` 这一个源码文件，不用装几十个 G 的 Visual Studio，直接双击根目录的 `build.cmd` 就能编出来。

脚本调用的是 Windows 自带的 `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`。因为自带的编译器只支持到 **C# 5**，所以源码里刻意避开了字符串插值、`?.`、`nameof` 这些新语法，别觉得奇怪。

## 几个细节与常见问题

* **安全吗？会不会封号？**
  本质就是国内玩家常用的「改 hosts 大法」，只动了 6 个 Steam 下载 CDN 的域名解析，不碰账号、不改游戏文件、不写注册表，和封号八竿子打不着。
* **会搞坏我原来的 hosts 吗？**
  每次写入前都会把原文件备份到 `%LOCALAPPDATA%\SteamFix\hosts.bak_日期时间`。而且写入前会自动检测原文件的编码（GBK / UTF-8 / UTF-16），原样回写，不会把你原来 hosts 里的中文注释搞成乱码。想彻底卸载的话，先跑一次 `SteamFix.exe --restore` 再把 exe 删了就行，干干净净。
* **杀毒软件报毒怎么办？**
  因为是个没买数字签名的单文件程序，加上需要申请管理员权限去改 `hosts`，部分杀软（包括 Windows Defender）可能会误报。不放心的话可以先跑 `--dry-run` 看看日志（运行日志在 `%LOCALAPPDATA%\SteamFix\steamfix.log`），或者直接看源码自己编译。
* **跑完提示「没找到任何可用节点」怎么办？**
  说明你们学校网络中心比较狠，在防火墙层面把 Steam 的 CDN IP 段全给封死了。这种情况改 DNS 已经救不了了，老老实实开加速器（UU / 雷神 / 奇游等）或者切热点吧。
* **过几天又卡住了怎么办？**
  CDN 节点 IP 隔段时间会轮换，再双击运行一遍 `SteamFix.exe` 重新抓一次最新的就行。

## 支持系统

**Windows 10 / 11**（32 位和 64 位都能跑）。

Linux 或 macOS 玩家如果也碰上这破事，原理完全一样，可以直接去 `src/SteamFix.cs` 里把那 6 个 CDN 域名抄出来，自己手动测几个可用 IP 填进 `/etc/hosts`。

## License

[MIT](LICENSE)
