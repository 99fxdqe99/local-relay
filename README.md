# LocalRelay

> **源码公开，免费自用。**
> 本项目为「源码公开」（Source-Available），**不是** OSI 认可的开源许可：可自由阅读、修改、自用，但**禁止任何商业用途**。详见 [LICENSE](LICENSE)。

一个单文件的本地转发中继：在本机开一个 HTTP 代理端口，把请求和 HTTPS 隧道统一转交给一个上游 HTTP 代理。

写给这类场景：某个程序不读系统代理，或者你只想让「这一个程序」走指定线路，别的流量保持原样。

## 使用前需要什么

- **一台 Windows 电脑**。Win10 / Win11 自带 .NET Framework，不用另装运行库。
- **你自己的上游 HTTP 代理**：地址、端口，需要认证的再准备用户名和密码。
  —— 本工具**不含**任何代理线路，只负责把流量转给你填的那个上游。
- 上游必须是 **HTTP 代理**（支持 `CONNECT`）。SOCKS5、UDP 不在支持范围。

这三样齐了，往下看怎么跑；不齐的话，程序能启动，但请求发不出去。

## 三分钟跑起来

不用编译，压缩包里已经带了 `LocalRelay.exe`：

1. 把 `relay.example.ini` 复制一份，改名 `relay.ini`
2. 打开它，填上你自己的上游代理：`upstream_host`、`upstream_port`，需要认证的再填 `upstream_user`、`upstream_pass`
3. 双击 `LocalRelay.exe`，看到 `已启动 127.0.0.1:8877 -> ...` 就好了

然后把要走上游的那个程序指向 `http://127.0.0.1:8877`。怎么指，见下面的「用法」。

不想用配置文件，也可以直接在命令行给参数：

```
LocalRelay.exe --listen 127.0.0.1:8877 --upstream 你的地址:端口 --user 用户名 --pass 密码
```

## 它能做什么

- 接收标准的 **HTTP 代理请求**（`CONNECT` 隧道 + 明文 `GET/POST`）
- 每条连接独立向上游发起 `CONNECT`，支持上游 **Basic 认证**
- 可选响应 `GET /proxy.pac`，给支持 PAC 的程序用（比如 Chromium 系浏览器）
- 并发上限、端口被占用时自动复用、建连超时

它 **不做** 的事：

- 不解密 TLS。隧道里是加密流，中继只是搬字节，看不到内容
- 不支持 UDP、不支持 SOCKS5、不做流量改写
- 不是 VPN。它只在被显式配置的那个程序里生效

## 编译

只需要 .NET Framework 自带的 `csc`，不依赖任何第三方库：

```
csc /target:exe /codepage:65001 /out:LocalRelay.exe /r:System.dll src\RelayCore.cs src\Program.cs
```

或者直接跑 `build.ps1`。

## 用法

```
LocalRelay.exe --config relay.ini
```

`relay.ini` 从 `relay.example.ini` 复制一份来填。也可以用命令行直接给参数：

```
LocalRelay.exe --listen 127.0.0.1:8877 --upstream 127.0.0.1:8080 --user 用户名 --pass 密码
```

启动后，把需要走这条线路的程序指向 `http://127.0.0.1:8877` 即可。

两类程序的配置方式不同：

- Chromium 系（Chrome / Edge / Electron 应用）：启动参数 `--proxy-server=http://127.0.0.1:8877`
- 其它程序：设置环境变量 `HTTP_PROXY` / `HTTPS_PROXY`（本机回环记得加进 `NO_PROXY`）

> 只加启动参数是不够的：Electron 应用会拉起子进程（比如 Go 写的语言服务），
> 子进程不认 `--proxy-server`，只认环境变量。两者都设才不漏。

## 可以当库用

`RelayCore.cs` 是自包含的，没有 UI 依赖，把它拷进你的项目直接 new 即可：

```csharp
RelayOptions opt = new RelayOptions();
opt.ListenPort = 8877;
opt.UpstreamHost = "127.0.0.1";
opt.UpstreamPort = 8080;

RelayCore core = new RelayCore();
core.Options = opt;
core.Log = delegate(string s) { Console.WriteLine(s); };
core.Start();
```

## 两个踩过的坑

代码里有两处注释标着「读超时必须为 0」，别随手改回去：

1. **读超时会杀死流式响应。** `TcpClient.ReceiveTimeout` 是「每次 read 的等待上限」，
   不是连接总时长。模型输出、SSE 这类流，思考十几秒才吐第一个字节是常态，
   设了 8 秒超时就会在中途抛出异常、静默断开，客户端看到的是 `unexpected EOF`。
2. **Nagle 会给小包额外加延迟。** 交互式请求是大量小包，`NoDelay = true` 之后
   每个包不再等 40ms 凑满。

## 限制

- 单连接吞吐受上游带宽限制，跟本机无关；多连接并发才能叠加
- 每次新建连接都要和上游重新握手，跨洲线路下这个成本是百毫秒级的
- 不做连接复用：隧道内是密文，无法判断一条响应在哪里结束，复用会串包

## 免责

仅供学习网络转发原理，以及在自己拥有或已获授权使用的网络中做线路调试。

不要把本项目的代码用于：出售或转售代理服务、代他人购买或充值、绕过服务提供方的计费与访问控制。

使用本项目产生的任何后果由使用者自行承担。

## License

源码公开，但**禁止商业使用**：可以自己学习、修改、自用，不能拿去卖，不能做成付费服务，不能预装进商业产品，也不能靠它代客部署收费。完整条款见 `LICENSE`。

需要商业授权，得单独取得版权持有人的书面同意。

注意：这不是 OSI 认可的开源协议，属于「源码公开、禁止商用」。放 GitHub 上会被标为非 OSI 许可，这是预期内的。
