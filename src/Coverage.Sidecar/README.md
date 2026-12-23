# Coverage Sidecar

这个项目是一个只依赖 ASP.NET Core 和 .NET 基础类库的 sidecar。它已打包进覆盖率基础镜像，与业务应用运行在同一容器，提供 `POST /coverage`：

1. `dotnet-coverage snapshot`；
2. 校验生成的是 Cobertura XML；
3. 使用 `multipart/form-data` 上传快照；
4. 上传成功后删除本地快照，失败时保留文件以便排查。

项目没有引用 Serilog、第三方 HTTP 客户端或其他业务类库。

代码按职责拆分在同一个 Sidecar 项目中：

- `Program.cs`：HTTP 路由、依赖注入和进程入口；
- `Models/SnapshotModels.cs`：请求、响应和并发异常模型；
- `Services/SnapshotService.cs`：执行快照、校验 Cobertura、组装上传字段和清理文件；
- `Upload/DispatcherUploadClient.cs`：向 Coverage.Dispatcher 发起 multipart 上传并读取 `runId`。

## 配置

| 环境变量 | 必填 | 说明 |
| --- | --- | --- |
| `COVERAGE_SIDECAR_ENABLED` | 否 | 默认 `1`；设为 `0` 不启动 sidecar。关闭覆盖率时也不会启动 sidecar。 |
Sidecar 固定监听 `0.0.0.0:6200`，不通过环境变量配置监听 IP 或端口。
快照文件固定写入 `/coverage/snapshots`，不通过环境变量配置目录。整个快照及上传操作的超时时间通过请求字段 `timeoutSeconds` 传入，默认 120 秒。

## 接口

```http
GET /health
POST /coverage
```

请求体：

```json
{
  "uploadUrl": "https://example.com/coverage-snapshot",
  "serviceUk": "coverage-sample-api",
  "env": "demo",
  "reportType": "incremental",
  "timeoutSeconds": 120
}
```

`uploadUrl` 是本次报告的完整 multipart 上传地址，必须是 HTTP 或 HTTPS 绝对 URL。`serviceUk` 必须与业务启动时 `dotnet-coverage collect --session-id` 使用的值一致，`env` 是本次报告的环境标识。`timeoutSeconds` 必须大于 0，未提供时默认为 120 秒。Sidecar 不在启动时配置这些业务参数，也不会拼接或修改 `uploadUrl`。`reportType` 支持 `auto`、`full`、`incremental`；未提供时默认为 `Full`。Sidecar 不接收 Git、构建、工单或路径映射参数。

Sidecar 当前上传的 multipart 字段为：`file`、`serviceUk`、`reportType`、`env`、`fileName`。Sidecar 不要求业务项目使用固定的环境变量名。Dispatcher 返回 JSON `runId` 时，sidecar 会在响应中透传。

Git 仓库访问令牌应由 dispatcher 管理，不要配置到 sidecar 或放进报告元数据。`buildSha` 是构建流水线提供的声明，不是镜像来源证明；需要可信构建元数据才能独立核实实际运行的代码版本。

其中 `reportType` 是上传元数据；无论哪种类型，sidecar 都生成当前 session 的累计快照，不会清除已有计数。分支差异分析和 HTML 报告由接收端完成。

成功返回：

```json
{
  "success": true,
  "fileName": "coverage-20261217093000123-....xml",
  "sessionId": "coverage-sample-api"
}
```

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
  -d '{"uploadUrl":"https://example.com/coverage-snapshot","serviceUk":"coverage-sample-api","env":"demo","reportType":"incremental","timeoutSeconds":120}'
```

demo 的 `start.sh` 使用 `SERVICEUK` 和 `ENV` 作为示例变量；接入其他业务时可以使用项目自己的变量名，只要请求中的 `serviceUk` 与采集进程的 session ID 一致即可。`localhost` 在容器内指容器自身；上传地址需要使用容器网络中可达的主机名。

一次只处理一个快照请求，并发请求返回 HTTP 409。参数错误返回 400，快照或上传失败返回 502；失败时保留已生成的快照并在 sidecar 日志中记录路径。可查看日志并手动处理保留文件，当前版本不会自动重试上传。

`GET /health` 只表示 sidecar 进程可响应，不检查业务 session 或上传服务的可用性。Sidecar 固定监听 `0.0.0.0:6200`，不提供 API key 校验。
