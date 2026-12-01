# Code signing policy

The Windows installer is built from this repository by the [Windows installer workflow](.github/workflows/windows-build.yml) on a GitHub-hosted Windows runner. GitHub Actions records the source revision and publishes the installer as a workflow artifact.

The current public test release is unsigned. Once the project is accepted, free code signing will be provided by [SignPath.io](https://signpath.io/), with the certificate provided by [SignPath Foundation](https://signpath.org/). Each signing request will be manually approved by the release maintainer. Third-party components such as WireGuard and the TAP driver keep their upstream signatures.

- Maintainer and committer — [wangnanot](https://github.com/wangnanot)
- Reviewer for external contributions — [wangnanot](https://github.com/wangnanot)
- Signing approver — [wangnanot](https://github.com/wangnanot)

Maintainers use multi-factor authentication for GitHub and will use it for SignPath.

## Privacy policy

When a user signs in, the desktop client sends the submitted email address and password to [Continm](https://continm.com/) over HTTPS. The client stores the returned session token in Windows Credential Locker. It uses that token to retrieve authorized sites and to request, renew or release a connection, including the selected site identifier and the generated WireGuard public key where needed. The private tunnel key is used by the local service and WireGuard to establish the connection. Signing out removes the saved token from Windows Credential Locker.

While connected, the client routes the site's network traffic through the configured WireGuard endpoint. A configured Layer 2 connection also transports Ethernet frames through VXLAN. Connection diagnostics can be saved to a file at the user's request. The client does not automatically upload those exports. [WireGuard privacy information](https://www.wireguard.com/privacy/) and [OpenVPN privacy information](https://openvpn.net/privacy-policy/) cover the respective upstream services. Windows and third-party components may have their own privacy settings.
