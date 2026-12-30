# .NET runtime coverage 基础镜像

这份镜像为业务 runtime 提供以下能力：

- .NET 10 ASP.NET Core runtime；
- `dotnet-coverage` 18.12.0；
- 已发布的 `Coverage.Sidecar.dll`；
- 供业务项目的启动脚本调用的覆盖率工具和 Sidecar 文件。

基础镜像只提供运行时文件，不设置业务启动 `ENTRYPOINT`。每个业务项目在 CI 中生成自己的 `start.sh`，由该脚本启动 Sidecar 和业务应用。

## 构建基础镜像

从仓库根目录执行：

```bash
docker build \
  --file dockerimage/Dockerfile \
  --tag dotnet-runtime-coverage:10.0-coverage \
  .
```

### 通过 GitHub Actions 构建并推送

在 GitHub 仓库的 Settings → Secrets and variables → Actions 中添加 `DOCKERHUB_TOKEN`，值为有权推送到 `18790997531/dotnet-runtime-coverage` 的 Docker Hub 访问令牌。

进入 Actions → **Build coverage base image** → **Run workflow**，选择要构建的分支并输入 Runtime 标签。

- 标签格式为 `主版本.次版本`，主版本至少为 `10`，例如 `10.0`、`11.0`。
- 可附加小写 `-rcN` 表示预发版，`N` 从 `1` 开始，例如 `10.0-rc1`、`11.0-rc1`。

标签最长 128 个字符。主版本、次版本和 rc 序号都不能有多余的前导零，例如 `010.0`、`10.00`、`10.0-rc0` 和 `10.0-rc01` 会被拒绝。

当前 `dockerimage/Dockerfile` 固定使用 .NET 10。标签只用于标识推送的镜像，本身不会切换镜像的 .NET 底层版本。

例如输入 `10.0` 后，工作流会构建并推送以下 `linux/amd64` 镜像。

```text
18790997531/dotnet-runtime-coverage:10.0
```

只推送输入的 tag；使用已有 tag 会更新该 tag 指向的镜像。

## 业务镜像使用方式

业务 Dockerfile 保留自己的 SDK build 阶段，runtime 阶段改为：

```dockerfile
FROM dotnet-runtime-coverage:10.0-coverage

WORKDIR /app
COPY --from=build /app/publish .
COPY start.sh /app/start.sh
RUN chmod 0755 /app/start.sh

EXPOSE 8080
CMD ["/app/start.sh"]
```

`start.sh` 负责启动 `/opt/coverage-sidecar/Coverage.Sidecar.dll`，再使用 `dotnet-coverage collect` 启动业务 DLL。两个进程位于同一个容器中，因此 Sidecar 可以连接业务进程的 coverage session。Sidecar 固定监听容器内 `0.0.0.0:6200`，业务代码可调用 `POST http://127.0.0.1:6200/coverage` 生成并上传快照。调用时必须显式传入完整 `uploadUrl`，请求字段见 `src/Coverage.Sidecar/README.md`。

关闭 sidecar 但继续采集覆盖率：

```yaml
environment:
  COVERAGE_SIDECAR_ENABLED: "0"
```

关闭覆盖率（同时不启动 sidecar）：

```yaml
environment:
  DOTNET_COVERAGE_ENABLED: "0"
```

每个业务容器应使用独立的 session ID 和输出目录。建议把可写的持久卷挂到 `/coverage`，同时保存 Sidecar 日志和上传失败的 XML。默认日志为 `/coverage/logs/coverage-sidecar-YYYYMMDD.log`，可用 `COVERAGE_SIDECAR_LOG_PATH` 指定文件模板。升级已有容器时，先重建基础镜像，再重建并部署业务镜像。详见 [Sidecar 日志排查](../src/Coverage.Sidecar/README.md#查看日志)。

```yaml
environment:
  SERVICEUK: nexusauth-sso
  DOTNET_COVERAGE_DIR: /coverage
volumes:
  - nexusauth-sso-coverage:/coverage
```

如果运行时自动发现没有包含目标程序集，可以显式指定要采集的 DLL：

```yaml
environment:
  DOTNET_COVERAGE_INCLUDE_FILES: /app/NexusAuth.Host.dll
```

业务镜像应替换为自己的主程序集，避免生成空报告。

## 报告生成

基础镜像只提供 `dotnet-coverage` 和 `Coverage.Sidecar`。业务启动脚本负责启动采集进程和 Sidecar。它不安装 `reportgenerator`，也不负责生成最终 HTML。

`Coverage.Dispatcher` 接收快照后负责保存快照并生成后续报告。Dispatcher 面向内网提供服务，所有入口均免鉴权，任何能连通它的人都可以上传、比较、查询和下载。业务或 DevOps 在调用 `POST /coverage` 时必须显式传入业务容器能访问的完整 `uploadUrl`，以及非空的 `serviceUk`、`env`、`issueKey`；Sidecar 只使用请求中的 `uploadUrl`，并上传覆盖率文件、这三个身份字段及可选 `buildSha`。建议由 CI 将业务构建的完整提交号注入 `COVERAGE_BUILD_SHA`，也可在请求里传 `buildSha`。更新 Sidecar 后，先重建基础镜像，再重建并发布业务镜像。

快照上传成功后由 Dispatcher 以 `serviceUk~env~issueKey` 作为标识，在存储根目录保存同名 `.xml` 和 `.json`。重复上传同一组三字段会替换快照并清除旧结果。CI 可通过 [Dispatcher 比较接口](../src/Coverage.Dispatcher/README.md) 传入三字段、仓库与 PR 号或显式分支，重读同一份 XML 生成 `.html` 报告；`buildSha` 用于核对，上传时未提供则可在首次比较中补齐。升级后必须重新上传快照，旧目录与旧索引不会迁移。

`snapshot` 需要连接业务容器内的采集 session，因此必须由业务容器内的 Sidecar、应用内部受保护接口或受控的容器编排命令触发。不要把 Docker socket 暴露给 Web 服务。多副本须分别使用唯一 session 标识。

## 覆盖范围选择

如果业务容器从启动后一直采集，报告包含容器启动以来的所有请求。若要得到一次测试运行的精确覆盖率，建议为每次测试创建独立的临时环境：

```text
创建测试环境和唯一 session
    -> 启动业务容器
    -> 执行自动化测试
    -> 点击生成报告，执行 snapshot
    -> 生成 HTML
    -> 测试环境销毁
```

如果只是开发期间查看当前服务收到的请求，使用长期运行的 session 即可。`snapshot` 可以生成当前采集状态的报告，之后服务仍然可以继续运行。`shutdown` 只在测试环境结束或需要关闭采集会话时调用。
