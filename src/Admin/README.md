# AwaConnect 中心管理页

本项目只构建 Linux 中心内置的浏览器管理界面。客户端的 AwAUI Web 控制台在 `src/Browser` 中。中心网页使用 Vite、React、TypeScript 和 Zustand，配合 [Arc UI](https://uiarc.dev/docs/installation) 的源码组件。发布后的页面从同一来源加载，无 CDN、第三方字体或外部脚本。

在仓库根目录运行 `./scripts/build-admin.sh`，需要 Node.js 24 和 pnpm 12.30.1。脚本使用冻结的 pnpm 锁文件，禁止依赖安装脚本，先检查类型，再构建、预压缩。使用 `./scripts/build-server.sh linux-x64` 或 `linux-arm64` 会自动包含这一步。若只运行 Vite，可以检查登录页外观。完整交互请连接内嵌网页的服务端，参见[启用后台](../../docs/center-admin.md)。

- `src/components/arc` 保存 [Arc UI 组件注册表](https://uiarc.dev/r/button.json) 的 MIT 源码。基础样式、按钮、状态点、复制按钮、分段选择、动效参数及依赖来自该注册表。保留原许可，复制按钮等文案做了中文适配。升级时核对来源和差异。
- `src/Setup.tsx` 包含首次安装、数据库连接测试、站点及账号编辑。首次安装直接运行 `./awaconnect-server`，打开 `http://127.0.0.1:7450/`。默认目录为当前目录下的 `./data`。管理页使用账号密码登录，本机一次性码仅用于旧实例登录或恢复。
- `src/model.ts` 负责同源请求和 Zustand 状态。令牌不进入持久存储、地址栏或 Cookie。页面活跃时刷新状态，隐藏后暂停轮询。
- `embed.mjs` 只嵌入入口和带内容散列的 JS、CSS、SVG。生产构建不提供源码映射。入口和管理 API 禁用缓存。静态依赖允许长期缓存，未声明 Brotli 支持的请求由服务端流式解压。
- 依赖升级时同步核对 `pnpm-lock.yaml`、`pnpm-workspace.yaml`、`scripts/admin-archives.txt` 和 `licenses/Center-Web.txt`。离线清单针对 Linux x64 构建机。真实浏览器冒烟用例在 `tests/ui/center.mjs`。
