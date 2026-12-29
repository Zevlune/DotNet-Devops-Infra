# Coverage Sidecar

Sidecar 基于 ASP.NET Core，已打包进覆盖率基础镜像，与业务应用运行在同一容器。调用 `POST /coverage` 后依次执行以下操作。

1. `dotnet-coverage snapshot`；
2. 校验生成的是 Cobertura XML；
3. 使用 `multipart/form-data` 上传快照；
4. 上传成功后删除本地快照，失败时保留文件以便排查。

项目使用 `Luck.Framework` 和 `Luck.Logging.Serilog`，版本由仓库根目录的 [Directory.Packages.props](../../Directory.Packages.props) 统一管理。

代码按职责拆分在同一个 Sidecar 项目中：

- `Program.cs`：HTTP 路由、依赖注入和进程入口；
- `Models/SnapshotModels.cs`：请求、响应和并发异常模型；
- `Services/SnapshotService.cs`：执行快照、校验 Cobertura、组装上传字段和清理文件；
- `Upload/DispatcherUploadClient.cs`：向 Coverage.Dispatcher 发起 multipart 上传并读取 `runId`。

## 配置

| 环境变量 | 必填 | 说明 |
| --- | --- | --- |
| `COVERAGE_SIDECAR_ENABLED` | 否 | 默认 `1`；设为 `0` 不启动 sidecar。关闭覆盖率时也不会启动 sidecar。 |
| `COVERAGE_SIDECAR_LOG_PATH` | 否 | 日志文件模板，包含文件名。基础镜像默认 `/coverage/logs/coverage-sidecar-.log`。 |
| `COVERAGE_UPLOAD_URL` | 否 | 配置后作为默认且唯一允许的上传地址，调用方可省略 `uploadUrl`；未配置时请求必须提供完整上传地址。 |
| `COVERAGE_BUILD_SHA` | 否 | 非空时优先作为上传的 `buildSha`；与请求中的非空 `buildSha` 冲突（忽略大小写比较）时拒绝请求。 |

Sidecar 固定监听 `0.0.0.0:6200`，不通过环境变量配置监听 IP 或端口。
快照文件固定写入 `/coverage/snapshots`，不通过环境变量配置目录。整个快照及上传操作的超时时间通过请求字段 `timeoutSeconds` 传入，默认 120 秒。

## 查看日志

日志同时输出到业务容器的控制台和文件。基础镜像中，日志按容器日期生成 `/coverage/logs/coverage-sidecar-YYYYMMDD.log`。单文件达到 100 MiB 后滚动，默认保留最近 30 个文件。直接用 dotnet 运行时，默认写到 Sidecar DLL 旁的 `logs/` 目录。日志级别和保留策略见 [appsettings.json](appsettings.json)。

运行本地上传联调后，可在仓库根目录查看日志。

```bash
tail -F demo/coverage-sample/coverage/logs/coverage-sidecar-*.log
docker compose -f docker-compose.upload.yml logs -f api
```

调用 `POST /coverage` 时用 `curl -i` 查看响应头，或运行 `upload-snapshot.py` 查看输出。复制 `X-Trace-Id`，搜索同一次请求的采集、校验、上传和清理记录。

```bash
grep -F '替换成响应中的追踪 ID' demo/coverage-sample/coverage/logs/coverage-sidecar-*.log
```

- 返回 400 时查看 `Snapshot request rejected`，检查请求参数。409 表示另一个快照正在执行。
- 返回 502 时查看 `Stage` 和异常信息。`prepare` 表示准备目录，`snapshot` 表示调用采集工具，`validate-xml` 表示检查文件，`upload` 表示上传和读取回执，`cleanup` 表示清理。上传时可用 `Upload response` 区分接收端返回的状态码和 Sidecar 的 502。
- `RetainedPath` 记录失败时仍存在的 XML 在容器内的路径，`(none)` 表示没有可用文件。成功时按 `RunId` 查找 Dispatcher 上的报告。
- 找不到文件时先检查容器控制台的启动记录和目录写权限。日志目录无法创建时，Sidecar 会向标准错误输出原因并继续使用控制台。挂载 `/coverage` 后，宿主机目录需要允许容器运行用户写入。

## 接口

```http
GET /health
POST /coverage
```

请求体：

```json
{
  "uploadUrl": "https://coverage.example.com/api/coverage/ingest",
  "serviceUk": "coverage-sample",
  "env": "demo",
  "reportType": "incremental",
  "timeoutSeconds": 120,
  "issueKey": "TASK-123",
  "buildSha": "0123456789abcdef0123456789abcdef01234567"
}
```

配置了 `COVERAGE_UPLOAD_URL` 时，请求可省略 `uploadUrl`，也可显式传入相同地址；未配置时必须提供完整 HTTP 或 HTTPS 上传地址。`serviceUk` 必须与业务启动时 `dotnet-coverage collect --session-id` 使用的值一致，`env` 是本次报告的环境标识。`timeoutSeconds` 必须大于 0，未提供时默认为 120 秒。Sidecar 不会拼接或修改 `uploadUrl`。`reportType` 支持 `auto`、`full`、`incremental`；未提供时默认为 `Full`。

`issueKey` 可选。Sidecar 会去除其首尾空白；空值或仅空白按未提供处理，去除空白后超过 512 个字符时返回 HTTP 400。解析后非空时，以同名 multipart 字段上传。

`buildSha` 可选，Sidecar 会去除首尾空白。`COVERAGE_BUILD_SHA` 非空时优先使用该环境变量：如果请求也提供了非空 `buildSha`，两者必须忽略大小写一致，否则返回 HTTP 400；环境变量为空时使用请求中去除空白后的值；两者都为空时不发送该字段。最终解析出的非空 `buildSha` 必须恰好是 40 或 64 位 ASCII 十六进制字符，否则返回 HTTP 400。

Sidecar 上传的 multipart 字段为：`file`、`serviceUk`、`reportType`、`env`、`fileName`，以及解析后非空时才发送的 `issueKey` 和 `buildSha`。Sidecar 不要求业务项目使用固定的环境变量名。上传到 `/api/coverage/ingest` 时，Sidecar 要求接收端返回 2xx 和 JSON 中有效的 32 位十六进制 `runId`，然后才清理本地快照并透传 runId。缺失或无效的回执会返回 502，并保留 XML。

Git 仓库访问令牌应由 dispatcher 管理，不要配置到 sidecar 或放进报告元数据。`buildSha` 是构建流水线提供的声明，不是镜像来源证明；需要可信构建元数据才能独立核实实际运行的代码版本。

其中 `reportType` 只是上传元数据；无论 `auto`、`full` 还是 `incremental`，sidecar 都只生成当前 session 的累计快照，不提供也不执行 reset、clear 或删除基线数据。分支差异分析和 HTML 报告由接收端完成。

## 上传地址约束

设置 `COVERAGE_UPLOAD_URL` 后，Sidecar 只允许上传到该固定地址。请求中省略 `uploadUrl` 时使用该地址；显式提供时，协议、主机、端口、路径和查询参数必须完全匹配，且不能带用户信息或 URL 片段。地址不匹配会在采集前返回 400。上传禁止自动重定向。

未设置 `COVERAGE_UPLOAD_URL` 时，请求必须提供完整上传地址。请限制 6200 端口的访问范围。

成功返回：

```json
{
  "success": true,
  "fileName": "coverage-20261217093000123-....xml",
  "sessionId": "coverage-sample",
  "runId": "0123456789abcdef0123456789abcdef"
}
```

使用返回的 `runId` 可以在 Dispatcher 下载原始文件。Dispatcher 面向内网提供服务，所有入口均免鉴权，任何能连通它的人都可以上传、比较、查询和下载。也可按需求、服务、环境和 GitHub PR 生成增量报告，详见 [Dispatcher 操作说明](../Coverage.Dispatcher/README.md)。

## 容器部署

基础镜像只打包 Sidecar，不设置业务启动 `ENTRYPOINT`。业务项目应在 CI 中生成 `start.sh`，将它复制进业务镜像，由它先启动 Sidecar，再启动带覆盖率采集的应用。两个进程必须位于同一个容器中，才能共享 coverage session：

```dockerfile
FROM dotnet-runtime-coverage:10.0-coverage
WORKDIR /app
COPY --from=build /app/publish/ ./
COPY start.sh /app/start.sh
RUN chmod 0755 /app/start.sh
CMD ["/app/start.sh"]
```

`start.sh` 的核心逻辑如下：

```bash
dotnet /opt/coverage-sidecar/Coverage.Sidecar.dll &
sidecar_pid=$!

session_id="${YOUR_PROJECT_SESSION_ID}"

dotnet-coverage collect \
  --session-id "${session_id}" \
  --output /coverage/coverage.cobertura.xml \
  --output-format cobertura \
  -- dotnet Your.App.dll &
application_pid=$!
wait "${application_pid}"
```

实际脚本还应处理停止信号，并在一个进程退出时停止另一个进程。业务应用在容器内通过 `http://127.0.0.1:6200/coverage` 调用 Sidecar，不需要新增 Sidecar 容器。

业务容器还需要设置 `DOTNET_COVERAGE_FORMAT=cobertura`，并保留业务程序集的 PDB。必要时设置 `DOTNET_COVERAGE_INCLUDE_FILES` 指向业务 DLL。业务项目可以使用自己的环境变量名或 CI 生成的启动脚本保存 session ID，但调用 `/coverage` 时传入的 `serviceUk` 必须与采集进程的 session ID 一致。

## 使用示例

在仓库根目录构建包含 sidecar 的基础镜像：

```bash
docker build -f dockerimage/Dockerfile -t dotnet-runtime-coverage:10.0-coverage .
```

仓库中的 demo 将 sidecar 端口映射到宿主机回环地址，供本地联调。把上传地址改成实际可从容器访问的接收服务：

```bash
cd demo/coverage-sample
docker compose up -d --build

curl http://localhost:5080/greet/Alice
curl -X POST http://localhost:6200/coverage \
  -H 'Content-Type: application/json' \
  -d '{"uploadUrl":"https://coverage.example.com/api/coverage/ingest","serviceUk":"coverage-sample","env":"demo","reportType":"incremental","timeoutSeconds":120,"issueKey":"TASK-123","buildSha":"0123456789abcdef0123456789abcdef01234567"}'
```

本地快速验证可用[上传联调配置](../../demo/coverage-sample/README.md#本地上传联调)。单独运行 demo 的 `docker-compose.yml` 暴露 `COVERAGE_UPLOAD_URL` 和 `COVERAGE_BUILD_SHA`，默认值均为空；`SERVICEUK` 默认保持为 `coverage-sample`，`start.sh` 使用 `SERVICEUK` 和 `ENV` 作为示例变量。配置 `COVERAGE_UPLOAD_URL` 后，请求可省略 `uploadUrl`，也可显式传入相同地址；未配置时须在请求中提供完整上传地址。接入其他业务时可以使用项目自己的变量名，只要请求中的 `serviceUk` 与采集进程的 session ID 一致即可。`localhost` 在容器内指容器自身；上传地址需要使用容器网络中可达的主机名。

一次只处理一个快照请求，并发请求返回 HTTP 409。参数错误返回 400，快照或上传失败返回 502；失败时保留已生成的快照并在 sidecar 日志中记录路径。可查看日志并手动处理保留文件，当前版本不会自动重试上传。

`GET /health` 只表示 sidecar 进程可响应，不检查业务 session 或上传服务的可用性。Sidecar 固定监听 `0.0.0.0:6200`，应在容器或网络层限制调用方访问。
