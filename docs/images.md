# 镜像:怎么出、怎么搬、怎么推仓库

| 默认镜像名 | Dockerfile(相对仓库根目录) | 构建上下文 |
| --- | --- | --- |
| `velashell/market-api:latest` | `src/VelaShell.Market.Api/Dockerfile` | 仓库根目录 `.` |
| `velashell/market-web:latest` | `build/web.Dockerfile` | `src/VelaShell.Market.Web` |

## 从源码构建

只改后端时,从仓库根目录构建并启动新镜像:

```bash
docker compose build api
docker compose up -d api
```

不用 Compose 时,对应的构建命令是:

```bash
docker build -f src/VelaShell.Market.Api/Dockerfile -t velashell/market-api:latest .
```

最后的 `.` 不能换成 API 项目目录:还原依赖需要根目录的 `Directory.*.props` 和同级项目。
Dockerfile 在 SDK 阶段编译并发布 API,最终镜像以非 root 用户运行。

要构建整套服务,先在 `src/VelaShell.Market.Web` 运行 `bun install` 和 `bun run build`,
再回仓库根目录执行 `docker compose up -d --build`。web 镜像只把 `dist/` 装进 nginx。

也可以沿用发布脚本;它默认先打包前端,已有可用的 `dist/` 时可传 `-SkipWebBundle`:

```powershell
pwsh ./build/Publish-Images.ps1               # 两个镜像 → 本机 Docker
pwsh ./build/Publish-Images.ps1 -Service api  # 只构建后端
```

## 搬到另一台机器(离线)

```powershell
pwsh ./build/Publish-Images.ps1 -Archive
# 或者直接落到已挂载的共享目录
pwsh ./build/Publish-Images.ps1 -Archive -OutputDir Z:\velashell-market
```

默认输出到 `build/`。把归档复制到目标机后加载:

```bash
docker load -i velashell-market-api.tar.gz
docker load -i velashell-market-web.tar
docker compose up -d
```

## 推到自建 Harbor

```powershell
docker login harbor.easilynet.top
pwsh ./build/Publish-Images.ps1 -Push -Tag 2026-09-12
```

推上去是 `harbor.easilynet.top/velashell/market-api:2026-09-12` 与
`harbor.easilynet.top/velashell/market-web:2026-09-12`。

`-Registry` 默认就是 `harbor.easilynet.top`,推别处才需要传;**光有默认值不会推,
必须给 `-Push`** —— 否则日常的本机构建会顺手推一趟远端。

几件要先知道的:

- **Harbor 里要先建好 `velashell` 这个项目。** Harbor 不会自动创建项目,
  没建就是推的时候被拒。镜像名的第一段就是项目名,所以三个镜像
  (`velashell/market-api`、`velashell/market-web`、认证的 `velashell/identity`)
  共用这一个项目。
- 构建机先登录 Harbor;使用自签证书时,需将 CA 配置为 Docker 信任的证书。
- **别用 `:latest` 往 Harbor 推。** 带上 `-Tag`,否则回滚时无从选起。

推完之后,目标机上**不用改 compose** —— 两个 `image:` 都读环境变量,在 `.env` 里写全名:

```ini
MARKET_API_IMAGE=harbor.easilynet.top/velashell/market-api:2026-09-12
MARKET_WEB_IMAGE=harbor.easilynet.top/velashell/market-web:2026-09-12
```

然后 `docker compose pull && docker compose up -d`。
不写这两行时用的是本机构建出来的 `velashell/market-api:latest` / `velashell/market-web:latest`。
