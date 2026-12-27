# 第三方组件声明

Talos Desk 以 Apache-2.0 发布(见 [LICENSE](LICENSE))。下列第三方组件按各自许可使用,
其版权与许可条款不因本项目的许可而改变。分发二进制时请随安装包保留本文件。

## 随产品分发

| 组件 | 版本 | 许可 | 用途 |
|---|---|---|---|
| BouncyCastle.Cryptography | 2.7.0 | MIT | Ed25519 签名、ML-KEM 等 .NET 未提供的密码学原语 |
| System.IO.Ports | 10.0.14 | MIT | 串口会话 |
| Microsoft.Windows.CsWin32 | 0.3.371 | MIT | 编译期生成 Win32 / COM 互操作代码 |
| PdfPig | 0.1.9 | Apache-2.0 | 知识库 PDF 文本提取 |
| .NET Runtime / WPF | 10.0 | MIT | 自包含发布时随包携带的运行时 |

## 系统运行时依赖(不随产品分发)

- Windows 的 TalosLink 采集使用系统 DXGI/D3D11；H.264 编解码使用系统 Media Foundation MFT，遵循 Windows 系统组件许可。
- Linux 的 X11 采集可使用 MIT-SHM 扩展。视频后端按需加载系统 `libavcodec.so.58–62` 与 `libavutil.so.56–60`；FFmpeg 的实际许可取决于系统安装版本及构建选项，参见该发行版的版权和许可文件。
- Linux 软件编码仅选择系统 FFmpeg 的 `libopenh264` 编码器。OpenH264 源码采用 BSD-2-Clause；系统组件的版权、许可及适用的专利条款由其供应方提供。
- 不下载、捆绑或分发上述视频库，不选择 GPL `libx264` 编码器。缺少可用系统组件时回退无损画面，不自动安装依赖。

## 仅测试工程(TalosDesk.Tests，不随产品分发)

| 组件 | 版本 | 许可 |
|---|---|---|
| Microsoft.NET.Test.Sdk | 17.12.0 | MIT |
| xunit | 2.9.2 | Apache-2.0 |
| xunit.runner.visualstudio | 2.8.2 | Apache-2.0 |

## 仅开发工具(tools/，不随产品分发)

| 组件 | 版本 | 许可 |
|---|---|---|
| BouncyCastle.Cryptography | 2.6.2 / 2.7.0 | MIT |
| System.Drawing.Common | 9.0.0 | MIT |
| System.Security.Cryptography.ProtectedData | 10.0.0 | MIT |

各组件完整的许可全文与版权行,见 NuGet 缓存中对应包内的 `LICENSE` / `LICENSE.txt`。

## 随源码入库的参考实现(不参与编译)

`tools/` 下保留了若干上游参考源码,仅用于实现对照。它们不参与产品编译
(csproj 中 `tools/**` 已从 `Compile` 移除),也不进入免安装目录与安装包。

| 文件 | 来源 | 许可与版权 |
|---|---|---|
| tools/gocipher.go | Go 标准库 x/crypto/ssh `cipher.go` | BSD-3-Clause, Copyright 2011 The Go Authors |
| tools/mac.c | OpenSSH `mac.c` | BSD-2-Clause, Copyright (c) 2001 Markus Friedl |
| tools/ssh-agent.c | OpenSSH `ssh-agent.c` | BSD-2-Clause, Tatu Ylonen / Markus Friedl |
| tools/umac.c、tools/umac.h | UMAC 参考实现(RFC 4418) | Krovetz BSD 型, Copyright (c) 1999-2006 Ted Krovetz |
| tools/rfc4285.txt、rfc4418.txt、rfc8439.txt | IETF RFC 原文 | IETF Trust, 允许全文复制 |

Go 的 BSD-3-Clause 要求随分发附带下列声明(原文件里的 `LICENSE file` 指的就是它):

```
Copyright (c) 2009 The Go Authors. All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are
met:

   * Redistributions of source code must retain the above copyright
notice, this list of conditions and the following disclaimer.
   * Redistributions in binary form must reproduce the above
copyright notice, this list of conditions and the following disclaimer
in the documentation and/or other materials provided with the
distribution.
   * Neither the name of Google Inc. nor the names of its
contributors may be used to endorse or promote products derived from
this software without specific prior written permission.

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

## 产品代码中的移植与参考

- `Ssh/BCryptPbkdf.cs` 移植自 OpenBSD `lib/libutil/bcrypt_pbkdf.c`(ISC,
  Copyright (c) 2013 Ted Unangst);`Ssh/BCryptPbkdf.Constants.cs` 转写自
  OpenBSD `src/lib/libc/crypt/blowfish.c`(2 条款 BSD, Copyright (c) 1997-2002
  Niels Provos)。两段声明已置于对应文件头,按原许可要求随副本保留。
- 其余协议实现(SSH / RDP / VNC / QUIC / TLS / VMess / REALITY / Salamander)
  是按 RFC 与公开协议规范独立实现。源码注释里出现的 v2ray-core、Xray-core、
  FreeRDP / winpr、Hysteria2、TightVNC 均指**线上格式与行为对照**,未复制其源码;
  其中协议常量(算法名、字节布局、KDF 向量)属协议事实,不受版权保护。

## 发行纪律

- `tools/tvnviewer/`(TightVNC Viewer, GPLv2)与 `ref/`(Xray-core 片段, MPL-2.0)
  只在本机做对照,已在 `.gitignore` 中排除,**不得进入任何发行物**:两者都带
  copyleft 义务,一旦随包分发就得单独提供其源码并声明它们不属于 Apache-2.0
  授权范围。MPL-2.0 允许并入宽松许可项目(文件级条款随文件走),Xray 片段
  若将来移植进产品,需在对应文件保留 MPL-2.0 声明。
- `tools/rdp_ref/pm.etl`、`server.cer`、`ref810.rdp` 是取证产物(非第三方代码),
  含测试环境信息,建议移出版本库而不是随仓库公开。
