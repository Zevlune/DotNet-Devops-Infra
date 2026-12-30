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

## 本地上传联调

从仓库根目录执行。使用独立的镜像标签和 Compose 项目，三个端口只供本机调用。无需 GitHub 令牌或构建 SHA。

```bash
docker build -f dockerimage/Dockerfile -t dotnet-runtime-coverage:upload-local .
docker compose -f docker-compose.upload.yml up -d --build
curl -fsS --retry 10 --retry-connrefused http://127.0.0.1:5080/health
python3 demo/coverage-sample/scripts/upload-snapshot.py
```

脚本无参数时默认使用 `issueKey=DEMO-VERIFY`、`SERVICEUK=coverage-sample`、`ENV=demo`，并在 Sidecar 请求体中传入本地联调地址 `http://dispatcher:8080/api/coverage/ingest`。也可以在第一个参数传入其他 `issueKey`，或在 `issueKey` 后追加业务容器可访问且指向同一 Dispatcher 的完整 `uploadUrl`：

```bash
python3 demo/coverage-sample/scripts/upload-snapshot.py REQ-123 http://host.docker.internal:8080/api/coverage/ingest
```

脚本调用示例业务、触发 Sidecar，按 `GET /api/coverage/reports/{name}.json` 查询状态，下载并校验 `.xml`，再核对宿主存储根目录下的 `{name}.xml`。它还会输出 Sidecar 返回的 `X-Trace-Id`，可用于[定位一次请求的日志](../../src/Coverage.Sidecar/README.md#查看日志)。在仓库根目录运行 `tail -F demo/coverage-sample/coverage/logs/coverage-sidecar-*.log` 可实时查看文件，或运行 `docker compose -f docker-compose.upload.yml logs -f api` 查看容器控制台。

也可以单独触发上传并查看响应头。

```bash
curl -isS http://127.0.0.1:6200/coverage \
  -H 'Content-Type: application/json' \
  -d '{"uploadUrl":"http://dispatcher:8080/api/coverage/ingest","serviceUk":"coverage-sample","env":"test","issueKey":"DEMO-VERIFY"}'
```

- 调用 `POST /coverage` 时必须显式传入完整 `uploadUrl`，并必传非空 `serviceUk`、`env`、`issueKey`。本地联调使用 `http://dispatcher:8080/api/coverage/ingest`，由业务容器通过 Compose 网络访问 Dispatcher。Dispatcher 面向内网提供服务，所有入口均免鉴权，任何能连通它的人都可以上传、比较、查询和下载。
- 上例生成 `name=coverage-sample~test~DEMO-VERIFY`。通过 `GET http://127.0.0.1:8080/api/coverage/reports/coverage-sample~test~DEMO-VERIFY.json` 查询状态，通过同名 `.xml` 地址下载快照。宿主机默认文件为仓库根目录的 `coverage-data/coverage-sample~test~DEMO-VERIFY.xml`，可通过 `COVERAGE_STORAGE_ROOT_DIR` 改为大盘目录。
- 上传成功后的状态为 `received`，不会自动发起 Git 对比。重复上传同一组三字段会替换 XML、重写 JSON 并清除旧结果。未传构建 SHA 时，可在首次比较请求中显式补齐。
- 结束联调可执行 `docker compose -f docker-compose.upload.yml down`。XML 仍保留在挂载目录。

下文介绍单独运行 demo 并接入外部 Dispatcher 的方式。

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

要接入 Dispatcher，启动 demo 前请设置 `COVERAGE_BUILD_SHA` 为业务镜像构建时的完整提交号。修改环境变量后执行 `docker compose up -d`，再发起业务请求。每次调用 `/coverage` 都必须在请求体中显式传入业务容器能访问的完整 `uploadUrl`，Sidecar 只使用该请求地址。更新 Sidecar 代码后，需要按第 1、2 步依次重建基础镜像和 demo 镜像。

在调用过业务接口后触发采集。下面显式传入完整上传地址。

```bash
curl -fsS http://127.0.0.1:6200/coverage \
  -H 'Content-Type: application/json' \
  -d '{"uploadUrl":"https://coverage.example.com/api/coverage/ingest","serviceUk":"coverage-sample","env":"dev","issueKey":"REQ-123"}'
```

快照临时存放在容器 `/coverage/snapshots/`，对应宿主机 `demo/coverage-sample/coverage/snapshots/`。上传成功后会清理该临时文件。Dispatcher 在存储根目录直接保存 `coverage-sample~dev~REQ-123.xml` 和 `coverage-sample~dev~REQ-123.json`，比较后再生成同名 `.html`。重复上传同一组三字段会替换快照并清除旧结果。查看实际挂载源目录可执行以下命令。

```bash
docker inspect "$(docker compose ps -q api)" --format '{{range .Mounts}}{{println .Source "->" .Destination}}{{end}}'
```

如果只想查看本地 XML，执行 `./scripts/generate-report.sh`，输出在 `coverage/coverage.snapshot.cobertura.xml`。这个脚本单独调用采集工具，不发起上传。

## 6. 获取 HTML 报告

按 [Dispatcher 操作说明](../../src/Coverage.Dispatcher/README.md) 将相同的 `serviceUk`、`env` 和 `issueKey` 连同仓库与 PR 号提交到 `POST /api/coverage/compare`。本 demo 的构建上下文是仓库子目录，需要设置 `repositorySubdirectory` 为 `demo/coverage-sample`。每次比较都会重新提供 Git 参数；`buildSha` 可省略，传入时作为核对条件，若上传时没有 SHA 也可在首次比较中补齐。

```bash
curl -fsS "https://coverage.example.com/api/coverage/compare" \
  -H 'Content-Type: application/json' \
  -d '{
    "serviceUk":"coverage-sample","env":"dev","issueKey":"REQ-123",
    "repository":"org/repo","pullRequestNumber":7,
    "repositorySubdirectory":"demo/coverage-sample"
  }'
```

显式分支比较时，使用 `source` 和 `target` 代替 `pullRequestNumber`。比较完成后通过返回的 `reportUrl` 下载 HTML；快照状态和结果由 `GET /api/coverage/reports/{name}.json` 返回。

旧版 `coverage-data/runs/`、`metadata.json`、`state.json` 和 `result.json` 不再读取。升级到本版本后，每个 `serviceUk`、`env`、`issueKey` 组合都必须重新上传一份快照，历史快照不会自动迁移。

宿主机的 xUnit 测试不会计入容器内的采集 session。

停止并清理容器：

```bash
docker compose down
```

`docker compose down` 会让 `/app/start.sh` 停止业务进程和 Sidecar，并按 `DOTNET_COVERAGE_OUTPUT` 写出最终文件 `coverage/coverage.cobertura.xml`。通过脚本单独生成的 XML 会保留在宿主机挂载目录。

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
