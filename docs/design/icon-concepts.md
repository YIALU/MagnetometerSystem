# 软件图标「地磁双弧」

2026 年 12 月 27 日选定 A1「地磁双弧」。金色圆球代表地球，红蓝两弧表示环绕地球的磁力线。两端的缺口沿倾斜 20° 的磁轴排列。白色圆角底板外沿有一圈淡灰蓝细边，在浅色背景上也能看清轮廓。

<img src="../../src/MagnetometerSystem.App/Assets/Magnetometer.png" alt="地磁双弧" width="160" height="160">

## 源文件与用途

| 矢量源文件 | 输出尺寸（像素） |
| --- | --- |
| [主稿](../../src/MagnetometerSystem.App/Assets/Magnetometer.svg) | 40、48、64、96、128、256 及 1024 |
| [小尺寸稿](../../src/MagnetometerSystem.App/Assets/Magnetometer-small.svg) | 16、20、24、32 |

主稿中双弧与圆球整体缩放系数为 0.66。小尺寸稿保留加宽的缺口，整体放大至 0.75，图形约占底板宽度的 78%。16 像素时使用 0.70，给弧线与边框之间多留一点空隙。渲染时将底板直边对齐到整像素，边框在 16 至 128 像素时宽 1 像素，256 像素时宽 2 像素。

两份 SVG 使用相同的 `0 0 1024 1024` 视图框，根元素不指定宽高。[生成脚本](../../tools/convert-app-icon.cjs) 为每个目标尺寸单独设置宽高并直接渲染，输出一张 [1024 像素透明 PNG](../../src/MagnetometerSystem.App/Assets/Magnetometer.png)，将其余十张 RGBA PNG 封装为[多尺寸 ICO](../../src/MagnetometerSystem.App/Assets/Magnetometer.ico)。

应用项目用同一个 ICO 生成 EXE 图标和主窗口的 WPF 资源。“关于”窗口沿用应用图标。Inno Setup 通过 `SetupIconFile` 使用该 ICO，开始菜单和桌面快捷方式指向应用 EXE，卸载列表也从该 EXE 取图标。

## 重新生成

只有修改图标时才需要 Node.js（20.9.0 或以上）、npm 和 sharp 0.35.4。构建应用和安装包直接使用已提交的 ICO。

在仓库根目录用 PowerShell 运行，第一行将渲染依赖装到 Git 忽略的目录，首次准备时执行一次即可。

```powershell
npm install --prefix artifacts/icon-tools --no-save --package-lock=false sharp@0.35.4
.\tools\Convert-AppIcon.ps1
```

也可直接用 `node tools/convert-app-icon.cjs` 执行相同的生成步骤。变更 SVG 后，一并提交更新的 PNG 和 ICO。检查时从 ICO 解出十帧，核对尺寸、透明背景和边缘过渡，在深浅两种底色上查看原大与放大效果。

## 历史方案

v0.5.1 选用旧版 B「磁铁与波形」。当时的正式图标采用深蓝圆角底、青色磁铁和琥珀色磁极，由透明 PNG 缩放生成八帧 ICO。以下三张图保留当时的审稿样式。

![A：M 与采样波形](icon-A-waveform.png)

![B：磁铁与波形](icon-B-magnet.png)

![C：多通道汇聚](icon-C-channels.png)

三张概念图由内置 imagegen 生成。共同提示：Windows 桌面磁力仪采集/绘图软件，深蓝圆角方块、青色主体与少量琥珀色，简洁厚线条、清晰负空间，避免文字、水印、复杂网格及设备模型；白色背景仅用于审稿。各自构图为 M 形采样波形加读数点、马蹄磁铁连接波形、三条曲线汇入环形传感标记。
