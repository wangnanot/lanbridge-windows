# 现场互联 Windows 客户端

面向现场工程师的 Windows x64 二层接入客户端，使用 C#、.NET 10 和 WinUI 3。Continm 站点通过 WireGuard + VXLAN 接入现场二层网络。

[下载 Windows 测试安装包](https://github.com/wangnanot/lanbridge-windows/releases) · [Code signing policy 与隐私说明](CODE_SIGNING.md)

## 登录和连接

1. 运行 out/installer/LanBridge-Setup-x64.exe，然后从开始菜单打开「LanBridge 现场互联」。
2. 使用 Continm 邮箱和密码登录，打开「我的站点」。
3. 选择在线站点，点「连接现场」。连接后打开工程软件搜索或访问设备。软件需要选择网卡时，选 LanBridge-TAP。
4. 「连接详情」显示本机和网关的三层 IP。点「打开网关 Web」进入当前所连网关的 8080 管理页面。

管理员在 Continm 网页的站点管理页面指定所有者或通过「站点成员」按邮箱授权。用户登录后会自动同步站点。现场网关在线时，应用会分配本机三层地址。现场网段留空时可以直接管理网关。填写现场网段后，应用还会为 LanBridge-TAP 分配现场地址。

客户端一次连接一个站点。关闭窗口会缩到托盘。点「断开现场」可以结束连接，侧栏账号按钮可以退出登录。客户端和安装向导默认跟随 Windows 显示语言，应用内可切换中文和英文。

从 0.2.7 开始，点侧栏「帮助 → 检查更新」可以下载更新。应用会核对安装包版本和 SHA-256，确认安装时会提示断开当前站点。0.2.6 及更早版本可下载安装包直接覆盖升级。

## 构建

使用 global.json 指定的 .NET 10 SDK 和 src/Vxlan/go.mod 指定的 Go 工具链。在项目根目录运行下面的命令。

    pwsh -File .\setup\Build.ps1

构建从本仓库的 src/Vxlan 编译 Windows VXLAN 转发程序。安装包内含应用运行时、后台服务、官方 WireGuard MSI，以及私有目录中的 TAP 驱动、网卡创建工具和该工具的运行库。客户端首次连接二层站点时创建 LanBridge-TAP 网卡。TAP 驱动来自 [OpenVPN 社区 9.27.0 发布](https://github.com/OpenVPN/tap-windows6/releases/tag/9.27.0)，tapctl 来自 [OpenVPN Community 2.7.9](https://github.com/OpenVPN/openvpn/tree/v2.7.9)。

内测安装包输出到 out/installer/LanBridge-Setup-x64.exe。正式包使用 Windows 可验证的组织代码签名证书。将证书和可用私钥配置到 Windows 个人证书存储后，通过下方命令构建。Windows SDK 的 SignTool 可用 -SignTool 传入完整路径。

    pwsh -File .\setup\Build.ps1 -Release -SigningCertificateThumbprint <证书指纹>

脚本依次签名并验签 MSI、Burn 引擎和安装 EXE。正式包输出到 out/installer/release/LanBridge-Setup-x64.exe。

## 实验室 OpenVPN 站点

本机注册的旧 .ovpn 站点需要另行安装 OpenVPN Community 客户端。原有测试流程通过 lab/start-l2.sh、lab/Register-LabSites.ps1 和 lab/Verify-L2.ps1 验证。管理员可以通过 setup/Register-Site.ps1 注册本机测试站点。

## 许可证

本仓库的源码采用 [MIT 许可证](LICENSE)。构建时下载的第三方依赖适用各自的许可证。
