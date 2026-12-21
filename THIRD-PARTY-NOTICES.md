# Third-party notices

RDP Hero is licensed under the MIT License (see `LICENSE`). It uses and, in its release builds,
redistributes the following third-party components. Each one stays under its own license.

| Component | Version | License | Copyright |
|---|---|---|---|
| [WPF UI](https://github.com/lepoco/wpfui) (`WPF-UI`) | 4.3.0 | MIT | Copyright (C) 2021-2026 Leszek Pomianowski and WPF UI Contributors |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | 8.4.2 | MIT | (c) .NET Foundation and Contributors |
| [SSH.NET](https://github.com/sshnet/SSH.NET) | 2026.0.1 | MIT | Copyright (c) Renci 2010-2026 |
| [Bouncy Castle Cryptography](https://www.bouncycastle.org/) (`BouncyCastle.Cryptography`) | 2.7.0 | MIT | Copyright (c) Legion of the Bouncy Castle Inc. 2000-2026 |
| [System.IO.Ports](https://github.com/dotnet/runtime) | 11.0.1 | MIT | (c) Microsoft Corporation |
| [Microsoft.Web.WebView2](https://aka.ms/webview) (SDK and `WebView2Loader.dll`) | 1.0.4402.50 | BSD 3-Clause (text below) | Copyright (C) Microsoft Corporation |
| [xterm.js](https://github.com/xtermjs/xterm.js) | 5.5.0 | MIT | Copyright (c) 2017-2019 The xterm.js authors; (c) 2014-2016 SourceLair Private Company; (c) 2012-2013 Christopher Jeffrey |
| [@xterm/addon-fit](https://github.com/xtermjs/xterm.js) | bundled with xterm.js | MIT | Copyright (c) 2019 The xterm.js authors |
| [.NET runtime](https://github.com/dotnet/runtime) (self-contained release builds) | 10 | MIT | (c) .NET Foundation and Contributors |

The full xterm.js license texts ship next to the files in `src/RdpHero/Assets/xterm/`. Microsoft's notices for
material inside the WebView2 SDK are in [licenses/WebView2-NOTICE.txt](licenses/WebView2-NOTICE.txt).

Not redistributed, used from Windows at run time: the Microsoft Remote Desktop ActiveX control
(`mstscax.dll`) and the Microsoft Edge WebView2 Runtime. Both are part of, or installed on, Windows
under Microsoft's own terms.

Test-only dependencies (xUnit, Microsoft.NET.Test.Sdk, coverlet) are not part of release builds.

## MIT License (applies to every component marked MIT above)

```
Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Microsoft.Web.WebView2 license

```
Copyright (C) Microsoft Corporation. All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are
met:

   * Redistributions of source code must retain the above copyright
notice, this list of conditions and the following disclaimer.
   * Redistributions in binary form must reproduce the above
copyright notice, this list of conditions and the following disclaimer
in the documentation and/or other materials provided with the
distribution.
   * The name of Microsoft Corporation, or the names of its contributors
may not be used to endorse or promote products derived from this
software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## Trademarks

Microsoft, Windows, Remote Desktop and WebView2 are trademarks of Microsoft Corporation. Passbolt is a
trademark of Passbolt SA. RDP Hero is an independent project and is not affiliated with, endorsed by or
sponsored by Microsoft, Passbolt SA, the mRemoteNG project or any other company named here.
