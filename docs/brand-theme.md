# Talos Desk 品牌与主题规范

这份文档同时是两样东西：一是桌面端界面所有视觉决定的依据（颜色/字号/圆角/图形语言），
二是交给图像模型生成 App 图标的输入。改主题先改这里，再改 `Themes/Dark.xaml`。

---

## 1. 定位与气质

| 项 | 内容 |
|---|---|
| 产品 | Talos Desk —— 网络与运维工程师的桌面工作台 |
| 干什么 | 管主机清单、开 SSH 终端、看设备监控、传文件、叫 AI 助手一起排障 |
| 使用者 | 一天盯着它八小时的人，屏幕旁边同时开着交换机 Web 界面和日志 |
| 气质 | 安静、克制、可信。像机房里那块不发光的铭牌，不像炫技的消费级 App |
| 要避免 | 霓虹渐变、玻璃拟态、卡通吉祥物、大圆角果冻感、饱和色块堆叠 |

名字取自希腊神话的青铜巨人 Talos：**被造出来围着岛走一圈、负责值守**。品牌故事落在
两个字上——**值守**。不是“智能”，不是“极速”，是“它一直在看着”。

---

## 2. 色彩

底色是近黑的中性冷灰（不带蓝紫倾向，避免和显示器上的终端配色打架），强调色只有一支，
青铜色只出现在品牌标识处，不进入功能区。

### 2.1 界面色板（`Themes/Dark.xaml` 同源）

| 用途 | 键名 | 值 | 说明 |
|---|---|---|---|
| 终端底 | `TermBgBrush` | `#0B0D12` | 最深一层，终端画布 |
| 画布底 | `BgBrush` | `#111318` | 页面底色 |
| 抬升面 | `BgElevBrush` | `#171A21` | 侧栏、卡片、顶栏 |
| 悬停/再抬升 | `Surface2Brush` | `#1D222C` | hover、选中底、悬浮层 |
| 凹陷面 | `BgInsetBrush` | `#0C0E13` | 输入框、代码块 |
| 细线 | `LineBrush` | `#232833` | 1px 分割、卡片描边 |
| 强调线 | `LineStrongBrush` | `#333B4A` | hover 时的描边、滚动条滑块 |
| 主文字 | `TextBrush` | `#DCDFE6` | 标题、正文 |
| 次文字 | `TextDimBrush` | `#8B93A3` | 说明、次要字段 |
| 弱文字 | `TextFaintBrush` | `#5C6474` | 元信息、占位 |
| 强调色 | `AccentBrush` | `#5B8CFF` | 唯一的功能强调色：焦点、主按钮、当前项 |
| 强调底 | `AccentFillBrush` | `#24304B` | 选中项的底色（不用纯色块） |
| 强调描边 | `AccentLineBrush` | `#37507F` | 输入框聚焦、卡片选中 |
| 成功 | `OkBrush` | `#4CC38A` | 在线、连接成功 |
| 警告 | `WarnBrush` | `#E5A445` | 延迟高、磁盘吃紧 |
| 危险 | `DangerBrush` | `#EF6B6B` | 断开、删除 |

### 2.2 品牌色（只给标识用）

| 用途 | 值 | 说明 |
|---|---|---|
| 青铜 | `BrandBronzeBrush` `#D8A657` | 神话来源，只出现在 logo 与「值守中」状态点 |
| 青铜暗 | `#8C6A31` | 青铜的暗部，压住亮度 |
| 标识底渐变 | `#3C63B8 → #25407A`（135°） | 22px 方块里的一点点体积感，不做发光 |

比例原则：**中性色 90% / 强调色 8% / 青铜 2%**。青铜一旦超过 2%，界面就开始像主题皮肤。

---

## 3. 字体与字号

| 用途 | 字体 | 字号 | 字重 |
|---|---|---|---|
| 页面标题（工具栏内） | Microsoft YaHei UI | 15 | 600 |
| 区块标题 | 同上 | 13 | 600 |
| 正文 / 列表主字段 | 同上 | 12.5 | 400 |
| 次要字段 | 同上 | 11.5 | 400 |
| 元信息 / 计数 | 同上 | 10.5–11 | 400 |
| 终端 / 地址 / 指纹 / 时间 | Cascadia Mono | 11.5 | 400 |

规则：**地址、端口、指纹、耗时、字节数一律等宽**。这些内容要能被上下对齐扫读，
用比例字体会让数字跳来跳去。

---

## 4. 间距、圆角、层级

- 间距梯度：2 / 4 / 6 / 8 / 10 / 14 / 18 / 24。页面外边距 16–18，卡片内边距 12–14。
- 圆角：控件 6、卡片 9、标签 4、头像方块 7、胶囊 999。
- 层级靠**底色差 + 1px 描边**，不靠阴影。深色界面里阴影几乎不可见，只会糊成一圈脏边。
- 分割线一律 1px、`LineBrush`；横向分割不贯穿到底，左右各留 14。

---

## 5. 图形语言

- 统一 **16×16 线框**，描边 1.3，圆头端帽，`StrokeLineJoin=Round`。
- 不引图标库，全部用 `Geometry` 写在主题文件里；图形只描述轮廓，不做双色。
- 已有词汇：主机（叠放方块）、监控（表盘+指针）、密钥、代理（环形箭头）、代码片段
  （尖括号）、笔记（折角纸）、端口转发（双向箭头）、指纹（盾）、日志（横线）、
  终端（窗口+`>`）、SFTP（文件夹+上箭头）、搜索、网格/列表/树、设置（三条滑块）。
- 状态点：6px 圆，在线 `OkBrush`，离线 `TextFaintBrush`，异常 `DangerBrush`。

---

## 6. App 图标规范（给图像模型）

### 6.1 构图

- 画布 1024×1024，图形居中，四周留白约 **12%**（≈120px）。
- 只有一个主体，不要文字、不要产品名、不要副标题。
- 图形必须在 **64×64** 下依然可读：细节层级不超过两级。
- 底：**透明** 或 **`#111318`**（与 App 深色底一致）。二选一，不要第三种。
- 形态语言：**平涂几何 + 极轻的单向渐变**（从左上到右下 2–4% 明度差），不要高光、
  不要内发光、不要投影、不要 3D 渲染、不要玻璃质感。

### 6.2 三个可直接使用的变体

**变体 A｜青铜方碑（推荐，最贴产品定位）**
一块竖直的青铜色方碑，顶边是平直的，碑身内嵌一枚亮蓝色的终端提示符 `>` 与一条下划线，
碑脚两道极短的横线暗示它“站在机房里”。青铜做主体色（`#D8A657` → `#8C6A31` 的竖向渐变），
提示符用 `#5B8CFF`。整体读起来：一块在值守的铭牌。

**变体 B｜拓扑 + 提示符**
三枚节点用 L 形折线连成一条主干（左上→右下），最右下那枚节点里嵌一个小的 `>`。
节点是圆角方块（不是圆点），线条粗细统一。全部 `#5B8CFF`，节点描边略亮，最右下节点核心点用青铜色。

**变体 C｜折线 T**
用一条折线和一条竖线构成字母 T 的骨架（T 的横画是折线，不是直线），横画左端向下折出一个
45° 的短尾，整体像 `>` 压在一个基座上。单色 `#5B8CFF`，配青铜色的小方块作为唯一的重音。

### 6.3 英文提示词（直接复制给图像模型）

```
App icon for a professional network operations desktop tool, square 1024x1024,
centered geometric mark occupying about 76% of the canvas with 12% safe margin,
flat vector style with a very subtle top-left to bottom-right gradient only,
no glow, no drop shadow, no bevel, no 3D, no glassmorphism, no text, no letters,
no mascot, no mascot-like character, minimal detail so it stays readable at 64px.

Concept: a bronze stele (upright rectangular slab with flat top and slightly
rounded corners) standing like a nameplate in a server room; inset in its face is
a bright terminal prompt: a chevron ">" followed by a short underscore baseline;
two very short horizontal lines at the bottom hint at a plinth.

Palette: bronze body #D8A657 to #8C6A31 vertical gradient, prompt symbol #5B8CFF,
background transparent (or flat #111318 if transparency is not supported),
no other colors.

Composition: perfectly centered, optically balanced, straight-on view, no
perspective, no rotation, generous negative space, crisp edges, uniform 4px
stroke weights where lines appear.
```

**负面提示词**（模型支持时一并给）：

```
text, letters, words, watermark, logo text, mascot, animal, face, gradient mesh,
neon, glow, lens flare, drop shadow, 3D render, isometric, glass, plastic shine,
photographic, busy detail, thin hairlines, more than four colors, purple tint
```

### 6.4 变体 B 的提示词替换段

把上面 “Concept” 段换成：

```
Concept: three rounded-square nodes connected by right-angle polyline segments
running from upper-left to lower-right, forming a small network spine; the last
node (lower right) contains a small chevron ">" inside it. Lines and nodes are
#5B8CFF with slightly brighter stroke on node outlines; the final node carries a
single bronze accent dot at its center (#D8A657).
```

### 6.5 生成后的验收清单

- [ ] 缩到 64×64 还能认出是「方碑 + 提示符」（或对应变体的主体）
- [ ] 缩到 16×16 不糊成一团，前景与底有至少 3:1 的对比
- [ ] 静音色：截图转灰度后，主体仍然是最亮的形状
- [ ] 没有出现任何文字笔画（模型很容易把 `>` 画成字母 C 或括号）
- [ ] 边缘干净，没有半透明毛边（导出 PNG-32，不要带 matte）

### 6.6 需要交付的文件

| 文件 | 尺寸 | 用途 |
|---|---|---|
| `talosdesk-icon-1024.png` | 1024×1024 | 母版，透明底 |
| `talosdesk-icon-256.png` | 256×256 | 安装包 / 关于窗口 |
| `talosdesk-icon-64.png` | 64×64 | 窗口图标 |
| `talosdesk-icon-16.png` | 16×16 | 标题栏小图标 |
| `talosdesk-mark-mono.svg` | 矢量 | 单色版：顶栏 logo 方块内使用（`#DCDFE6`） |

矢量单色版请同时给「填充版」和「线框版」两套，顶栏 22px 方块里用的是线框版。

---

## 7. 落地位置速查

| 视觉资产 | 文件 | 键名 |
|---|---|---|
| 颜色 / 字体 / 控件样式 | `Themes/Dark.xaml` | `BgBrush` … `BrandBronzeBrush` |
| 顶栏品牌块 | `MainWindow.xaml` | `BrandTile` 样式 + `IconBrand` 几何 |
| 主机卡片 | `Themes/Dark.xaml` + `Views/VaultView.Hosts.cs` | `HostCard` |
| 详情面板 | `Themes/Dark.xaml` | `AsidePanel` |
| 窗口图标 | `TalosDesk.csproj` 的 `ApplicationIcon` | 待生成后接入 |

图标的 1024 母版到手后，把 64 与 16 两档导出成 `app.ico` 放到工程根目录，
在 `.csproj` 里加 `<ApplicationIcon>app.ico</ApplicationIcon>`，窗口标题栏与任务栏
就会自动换成新标识；这一步等图确定后再做，避免每改一次图标就重打包。
