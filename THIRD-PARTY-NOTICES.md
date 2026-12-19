# Third-Party Notices / 第三方声明

AkiRoute bundles or links the following third-party components. This file is
informational and ships with every release package; it does not replace the
licenses themselves.

AkiRoute 打包或链接以下第三方组件。本文件随每个发布包分发，仅作信息披露，不替代各组件许可证原文。

## Xray-core (bundled executable and geo data)

- Component: `Assets/engine/xray.exe`, `Assets/rules/geoip.dat`, `Assets/rules/geosite.dat`
- Version: v26.3.27 (pinned in `tools/assets/xray-manifest.json`)
- License: Mozilla Public License 2.0 (MPL-2.0)
- Source: <https://github.com/XTLS/Xray-core/tree/v26.3.27>
- License text: <https://github.com/XTLS/Xray-core/blob/v26.3.27/LICENSE>
- The component is shipped unmodified. Corresponding source for the exact
  pinned version is available at the source link above.

## Windows App SDK / WinUI 3

- Components: `Microsoft.WindowsAppSDK` runtime files bundled by the
  self-contained publish, including the WebView2 runtime components
  (`Microsoft.Web.WebView2.Core.dll` / `WebView2Loader.dll`) that the SDK
  carries transitively.
- License: Microsoft Software License Terms for Windows App SDK.
- Source: <https://github.com/microsoft/WindowsAppSDK>

## Runtime and libraries

| Component | Version source | License |
|---|---|---|
| .NET runtime (Microsoft.NETCore.App, WindowsDesktop) | included framework version recorded in `manifest.json` | MIT — <https://github.com/dotnet/runtime/blob/main/LICENSE.TXT> |
| Microsoft.Web.WebView2 (Core / Loader, via WindowsAppSDK) | bundled with Windows App SDK 1.8 | Microsoft software license — <https://www.nuget.org/packages/Microsoft.Web.WebView2> |
| CommunityToolkit.Mvvm | `packages.lock.json` | MIT — <https://github.com/CommunityToolkit/dotnet> |
| YamlDotNet | `packages.lock.json` | MIT — <https://github.com/aaubry/YamlDotNet> |
| System.Drawing.Common / ProtectedData | `packages.lock.json` | MIT — <https://github.com/dotnet/runtime> |

## Fonts

- Plus Jakarta Sans — SIL Open Font License 1.1
- IBM Plex Mono — SIL Open Font License 1.1
- Fraunces — SIL Open Font License 1.1

Font files are used unmodified for UI typography.

## Removed from the package

- `wintun.dll` is not used by the current feature set (TUN support is not
  implemented) and is not fetched or shipped.

## No warranty

All components are provided "as is" under their respective licenses. AkiRoute's
own terms are in `LICENSE` at the repository root.
