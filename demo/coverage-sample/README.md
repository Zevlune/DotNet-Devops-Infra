# .NET 10 runtime coverage 示例

这个示例演示业务应用如何继承统一的 runtime coverage 基础镜像，并在业务项目自己的 `start.sh` 中启动 Sidecar 和覆盖率采集。

核心关系是：

```text
业务镜像 CMD: /app/start.sh
        |
        +--> dotnet Coverage.Sidecar.dll
        |
        +--> dotnet-coverage collect --session-id <SERVICEUK> --output <OUTPUT> -- dotnet CoverageSample.Api.dll
```

因此基础镜像只负责提供 `dotnet-coverage` 和 `Coverage.Sidecar.dll`。业务 `Dockerfile` 复制 CI 生成的 `start.sh`，由它负责启动两个进程。最终 HTML 由 Coverage.Dispatcher 生成。

## 项目结构

```text
demo/coverage-sample/
├── Dockerfile
├── docker-compose.yml
├── scripts/generate-report.sh
├── src/CoverageSample.Api/
└── tests/CoverageSample.Api.Tests/
```

解决方案文件为仓库根目录的 `Coverage.sln`。

API 提供：

- `GET /health`：调用 `GreetingService.GetHealthStatus(0)`。
- `GET /greet/{name}`：调用 `GreetingService.Greet(name)`。

`tests/CoverageSample.Api.Tests` 中的 xUnit 测试覆盖了 `Greet` 的部分业务逻辑，故意没有覆盖 `GetHealthStatus` 的全部分支，便于观察覆盖率差异。

## 1. 构建基础镜像

基础镜像需要已包含 `dotnet-coverage` 和 Coverage.Sidecar。它不设置业务启动入口；业务项目在 CI 中生成 `start.sh` 并复制进最终镜像。

在仓库根目录构建统一基础镜像：

```bash
docker build \
  --file dockerimage/Dockerfile \
  --tag dotnet-runtime-coverage:10.0-coverage \
  .
```

如果基础镜像由内部仓库或 CI 提供，只要把下方 `RUNTIME_IMAGE` 指向对应的 `10.0-coverage` 镜像即可。示例 `Dockerfile` 的默认值是：

```dockerfile
ARG RUNTIME_IMAGE=dotnet-runtime-coverage:10.0-coverage
```

## 2. 构建 demo 镜像

进入示例目录：

```bash
cd demo/coverage-sample
```

`docker-compose.yml` 会把 `RUNTIME_IMAGE` 作为 build arg 传给业务 `Dockerfile`，默认继承上一步构建的 `dotnet-runtime-coverage:10.0-coverage`：

```bash
docker compose build
```

如需显式指定其他基础镜像，可以执行：

```bash
RUNTIME_IMAGE=registry.example.com/dotnet/dotnet-runtime-coverage:10.0-coverage \
  docker compose build
```

## 3. 启动服务

先准备覆盖率挂载目录：

```bash
mkdir -p coverage
chmod 0777 coverage
docker compose up -d
```

服务启动后，业务镜像中的 `/app/start.sh` 会先启动 Sidecar，再用 `dotnet-coverage collect` 启动 `dotnet CoverageSample.Api.dll`。Compose 将宿主机 `./coverage` 挂载到容器 `/coverage`，并把容器 `8080` 端口映射到宿主机 `5080`。

查看日志：

```bash
docker compose logs -f api
```

## 4. 访问接口

应用启动后调用两个接口：

```bash
curl -fsS http://localhost:5080/health
curl -fsS http://localhost:5080/greet/Alice
```

预期返回：

```json
{"status":"healthy"}
{"message":"Hello, Alice!"}
```

这些请求会在运行中的业务容器里执行 `GreetingService`，对应代码会被本次 runtime coverage session 记录。

## 5. 生成并上传覆盖率快照

保持容器运行，然后执行脚本：

```bash
./scripts/generate-report.sh
```

脚本执行快照步骤：

1. 通过 `docker compose exec` 在业务容器内触发 `dotnet-coverage snapshot`，把当前 session 的 Cobertura 快照写到 `/coverage/coverage.snapshot.cobertura.xml`。
2. 调用 Sidecar `/coverage` 时传入完整 `uploadUrl`，将 Cobertura 快照上传到 Coverage.Dispatcher。

脚本实际执行的核心命令等价于：

```bash
docker compose exec -T api \
  dotnet-coverage snapshot \
  --output /coverage/coverage.snapshot.cobertura.xml \
  coverage-sample

curl -X POST http://localhost:6200/coverage \
  -H 'Content-Type: application/json' \
  -d '{"uploadUrl":"https://example.com/coverage-snapshot","serviceUk":"coverage-sample","env":"demo","reportType":"incremental","timeoutSeconds":120}'
```

`snapshot` 必须连接业务容器内部的采集 session，因此要在运行中的业务容器里执行。随后可以在宿主机看到：

```text
coverage/coverage.snapshot.cobertura.xml
coverage/coverage.snapshot.cobertura.xml
```

## 使用内置 sidecar 上传快照

demo 的 `/app/start.sh` 会在业务应用所在容器内启动 Sidecar。demo 将 sidecar 端口映射到宿主机回环地址，配置上传接收服务后可联调：

```bash
export SERVICEUK=coverage-sample
export ENV=demo
docker compose up -d
curl -X POST http://localhost:6200/coverage \
  -H 'Content-Type: application/json' \
  -d '{"uploadUrl":"https://example.com/coverage-snapshot","serviceUk":"coverage-sample","env":"demo","reportType":"full","timeoutSeconds":120}'
```

Sidecar 固定监听容器内 `0.0.0.0:6200`，容器内业务应用通过 `http://127.0.0.1:6200/coverage` 调用；不需要单独启动 Sidecar 容器。完整配置见 `../../src/Coverage.Sidecar/README.md`。

## 6. 获取 HTML 报告

调用 `/coverage` 时传入 `uploadUrl` 后，sidecar 会返回 Dispatcher 的 `runId`。随后由 Dispatcher 显式执行 compare，并通过 `GET /api/coverage/runs/{runId}/report.html` 返回最终 HTML 报告。

最终报告会包含变更代码覆盖率；xUnit 测试运行在宿主机测试进程中，不会自动计入容器内的 runtime coverage，它用于验证业务类本身。

停止并清理容器：

```bash
docker compose down
```

`docker compose down` 会让 `/app/start.sh` 停止业务进程和 Sidecar，并按 `DOTNET_COVERAGE_OUTPUT` 写出最终文件 `coverage/coverage.cobertura.xml`。快照文件在容器停止前仍然可用。

## 环境变量说明

这些变量由业务项目的 `/app/start.sh` 读取，业务代码不需要感知：

| 变量 | 示例值 | 作用 |
| --- | --- | --- |
| `DOTNET_COVERAGE_ENABLED` | `1` | 是否启用覆盖率。`1`、`true`、`yes` 时入口使用 `dotnet-coverage collect` 包裹业务 `CMD`；其他值（如 `0`）时直接执行 `CMD`。 |
| `SERVICEUK` | `coverage-sample` | 服务标识，同时作为本次采集的 session ID。启动 `collect` 和后续 `snapshot` 必须使用同一个 `SERVICEUK`；多实例部署时每个实例应使用不同 `SERVICEUK`。 |
| `DOTNET_COVERAGE_DIR` | `/coverage` | 容器内覆盖率产物目录。入口会确保目录存在，Compose 将宿主机的 `./coverage` 挂载到这里。 |
| `DOTNET_COVERAGE_OUTPUT` | `/coverage/coverage.cobertura.xml` | `dotnet-coverage collect` 的最终输出文件路径。会话结束时写出；`snapshot` 另写 `coverage.snapshot.cobertura.xml`，避免与最终 collect 输出冲突。 |
| `DOTNET_COVERAGE_INCLUDE_FILES` | `/app/CoverageSample.Api.dll` | 指定需要插桩和采集的业务程序集。业务项目应替换为自己的主 DLL；不配置时某些 runtime 场景可能生成空报告。 |

## 本地测试

在仓库根目录可运行 xUnit：

```bash
dotnet test Coverage.sln
```

## 常见问题

- `snapshot` 报找不到 session：确认容器仍在运行、`DOTNET_COVERAGE_ENABLED` 已开启，且使用的 `SERVICEUK` 与启动时一致。
- 报告没有命中代码：先调用 `/health` 和 `/greet/Alice`，再运行 `./scripts/generate-report.sh`。
- 写入 `/coverage` 失败：检查宿主机 `coverage` 目录权限，确保容器运行用户可写。
- 报告中的源码链接不可用：运行镜像只包含发布产物。覆盖率统计和行号仍可查看；若要浏览源码，需要让报告生成环境能访问对应版本的源文件。
- 报告没有程序集数据：为业务 DLL 设置 `DOTNET_COVERAGE_INCLUDE_FILES`，并确认该 DLL 与对应的 PDB 一起发布。
