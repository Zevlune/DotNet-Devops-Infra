# Coverage Dispatcher

`Coverage.Dispatcher` 是一个只依赖 ASP.NET Core 和 .NET 基础类库的 `net10.0` 后台服务，负责接收原始 Cobertura 快照、读取 Git 变更、计算变更行覆盖率、生成最终 HTML/JSON 报告并按配置发送通知。

## 项目结构

Dispatcher 在仓库根解决方案 `Coverage.sln` 中按职责拆分为以下项目，同时包含 `Coverage.Sidecar`：

- `src/Coverage.Dispatcher`：Web Host，仅保留 `Program.cs`、`README.md` 和 `fixtures/`，负责 API 端点与依赖注入组装。
- `src/Coverage.Dispatcher.Application`：模型、Cobertura 与 unified diff 解析、变更覆盖率计算、报告构建、运行服务以及 Git、通知、制品存储和构建来源验证接口。
- `src/Coverage.Dispatcher.Adapters`：GitHub/GitLab Git 适配器和邮件、钉钉、企业微信通知渠道。
- `src/Coverage.Dispatcher.Infrastructure`：本地文件与 S3 兼容制品存储，以及出站 URL 安全策略。
- `src/Coverage.Sidecar`：业务容器内的 Cobertura 快照与上传 sidecar。

## Dispatcher 与 Sidecar 的职责

`Coverage.Sidecar` 只负责在业务容器中抓取当前 session 的原始 Cobertura 快照，并使用 `multipart/form-data` 上传。Sidecar 不拉取 Git diff、不计算变更覆盖率、不生成最终报告，也不调用 `ReportGenerator`。

`Coverage.Dispatcher` 负责：

1. 接收并持久化原始 Cobertura XML 和上传元数据；
2. 通过 GitHub 或 GitLab API 解析 source/target 提交并获取 diff；
3. 解析 Cobertura，规范化路径，计算可执行的变更行覆盖率；
4. 用字符串和基础类库自行生成最终 HTML 与 JSON 报告；
5. 在配置开启时发送邮件、钉钉或企业微信通知。

## 接口

| 方法 | 路径 | 鉴权 | 说明 |
| --- | --- | --- | --- |
| `GET` | `/health` | 匿名 | 进程健康检查，不检查 Git、存储或通知依赖 |
| `POST` | `/api/coverage/ingest` | `X-API-Key`（配置后） | 接收原始 Cobertura multipart 上传，返回 `runId` |
| `POST` | `/api/coverage/runs/{runId}/compare` | `X-API-Key`（配置后） | **显式触发**一次比较并同步返回结果 |
| `GET` | `/api/coverage/runs/{runId}` | `X-API-Key`（配置后） | 查询状态、元数据和比较结果 |
| `GET` | `/api/coverage/runs/{runId}/report.html` | `X-API-Key`（配置后） | 返回生成的 HTML 报告 |

`POST /api/coverage/ingest` **不会自动触发比较**。当前版本必须再显式调用一次 `POST /api/coverage/runs/{runId}/compare`，请求体为空。比较完成后才会按通知配置发送通知。比较接口同步返回最终状态；同一 `runId` 的并发 compare 返回 `409`，不存在的 run 返回 `404`。

### 入站鉴权

设置 `COVERAGE_DISPATCHER_API_KEY` 后，所有 `/api/coverage/**` 请求必须携带：

```http
X-API-Key: <secret>
```

鉴权使用 SHA-256 后固定时间比较，避免简单字符串比较的时序差异。`/health` 保持匿名。

如果 sidecar 使用 `COVERAGE_UPLOAD_API_KEY` 作为上传凭证，应让 `COVERAGE_UPLOAD_API_KEY` 与 dispatcher 的 `COVERAGE_DISPATCHER_API_KEY` 使用同一密钥；sidecar 上传时会把该值放入 `X-API-Key` 请求头。

未设置 `COVERAGE_DISPATCHER_API_KEY` 时不启用入站鉴权。生产部署应始终设置密钥，并通过防火墙、反向代理或私有网络限制访问；服务对公网暴露时还应启用 TLS。容器监听 `0.0.0.0` 时必须特别确认鉴权和网络边界，默认的本地开发地址只应供本机访问。

## 上传协议

`POST /api/coverage/ingest` 只接受 `multipart/form-data`，字段如下：

| 字段 | 必填 | 说明 |
| --- | --- | --- |
| `file` | 是 | 原始 Cobertura XML 文件；dispatcher 原样保存 |
| `serviceUk` | 否 | 服务标识；Sidecar 当前发送的字段 |
| `reportType` | 否 | 报告类型元数据，例如 `full` / `incremental` |
| `env` | 否 | 环境标识；sidecar 从 `ENV` 读取 |
| `instanceId` | 否 | 实例标识；Sidecar 当前发送的字段 |
| `fileName` | 否 | 原始文件名元数据；存储路径不使用该值 |
| `provider` | 比较时必填 | `github` 或 `gitlab` |
| `repository` | 比较时必填 | `owner/repo`（GitHub）或 `group[/subgroup]/project`（GitLab），不能是 URL |
| `source` | 比较时必填 | 待验证的源码分支、标签或提交引用，比较前先解析为完整 SHA |
| `target` | 比较时必填 | 比较目标/基线分支、标签或提交引用，比较前先解析为完整 SHA |
| `buildSha` | 比较时必填 | 构建镜像配置声明的完整 Git commit SHA（40 或 64 位十六进制） |
| `issueKey` | 否 | 需求或工单号，用于报告与通知 |
| `pathPrefix` | 否 | 当前 run 的路径前缀；非空时覆盖 `COVERAGE_PATH_PREFIX` |
| `repositoryToken` | 否 | 仅用于本次 Git API 请求的令牌；只在进程内存中保留，不写入磁盘、结果、HTML、日志或通知 |

入站解析时读取 `serviceUk` 和 `instanceId`，并统一保存为这两个字段。查询运行状态的 JSON 使用 `serviceUk`、`instanceId`。业务容器使用的标准环境变量是 `SERVICEUK`、`INSTANCEID`、`ENV`。

上传成功返回：

```json
{
  "runId": "0123456789abcdef0123456789abcdef",
  "status": "received"
}
```

`repositoryToken` 优先于环境变量 `GITHUB_TOKEN` / `GITLAB_TOKEN`。进程重启后内存令牌丢失，此时应使用环境变量令牌或重新上传。Dispatcher 只将令牌放入 `Authorization: Bearer ...`（GitHub）或 `PRIVATE-TOKEN`（GitLab）请求头，不放入 URL。

## 本地存储

`COVERAGE_STORAGE_ROOT` 配置文件存储根目录；未配置时使用当前工作目录下的 `coverage-data`。每个 run 的文件结构为：

```text
runs/{runId}/coverage.xml
runs/{runId}/metadata.json
runs/{runId}/state.json
runs/{runId}/result.json
runs/{runId}/report.html
```

存储通过 Application 项目中的 `IArtifactStore` 抽象。Infrastructure 项目当前包含本地 `FileArtifactStore` 和 S3 兼容的 `S3ArtifactStore`，均只使用 .NET 基础类库，没有引用云 SDK：

```csharp
public interface IArtifactStore
{
    Task WriteAsync(string relativePath, Stream content, CancellationToken cancellationToken = default);
    Task WriteTextAsync(string relativePath, string content, CancellationToken cancellationToken = default);
    Task<string?> ReadTextAsync(string relativePath, CancellationToken cancellationToken = default);
    Task<Stream?> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default);
}
```

`Program.cs` 在 `COVERAGE_S3_ENDPOINT`、`COVERAGE_S3_BUCKET`、`COVERAGE_S3_REGION`、`COVERAGE_S3_ACCESS_KEY_ID`、`COVERAGE_S3_SECRET_ACCESS_KEY` 全部非空时选用 `S3ArtifactStore`，否则使用 `FileArtifactStore`。可选变量包括 `COVERAGE_S3_PREFIX`、`COVERAGE_S3_ADDRESSING_STYLE`（`path` 或 `virtual`）、`COVERAGE_S3_SESSION_TOKEN` 和 `COVERAGE_S3_ALLOW_INSECURE_LOOPBACK_HTTP`。S3 endpoint 必须是固定的 HTTP(S) URL，默认要求 HTTPS；仅本地回环联调允许显式开启 HTTP。

OSS、其他对象存储或自建存储当前未提供内置适配器。接入时应实现 `IArtifactStore` 并替换 `Program.cs` 中的 `IArtifactStore` 注册。原始 XML、运行状态、结果 JSON 和报告 HTML 都通过这一接口读写。

## Git Provider 配置

### GitHub

| 环境变量 | 默认值 | 说明 |
| --- | --- | --- |
| `GITHUB_API_BASE` | `https://api.github.com` | GitHub REST API 基地址 |
| `GITHUB_API_ALLOWED_HOSTS` | 空 | 自定义 API 主机白名单，逗号分隔；默认仅允许 `api.github.com` |
| `GITHUB_TOKEN` | 空 | 可选默认令牌；`repositoryToken` 优先 |
| `COVERAGE_GIT_TIMEOUT_SECONDS` | `30` | 单次 Git API 请求超时，最大 300 秒 |
| `COVERAGE_MAX_GIT_RESPONSE_BYTES` | `52428800` | 单个 Git API 响应大小上限 |

GitHub provider 依次调用：

1. `GET /repos/{owner}/{repo}/commits/{source}` 解析实际 source SHA；
2. `GET /repos/{owner}/{repo}/commits/{target}` 解析实际 target SHA；
3. `GET /repos/{owner}/{repo}/compare/{targetSha}...{sourceSha}`，使用固定 SHA 获取 diff；
4. 校验响应 `base_commit.sha` 等于固定 target SHA、`commits`/`head_commit` 包含固定 source SHA，并读取 `merge_base_commit.sha` 作为比较基线。

### GitLab

| 环境变量 | 默认值 | 说明 |
| --- | --- | --- |
| `GITLAB_API_BASE` | `https://gitlab.com/api/v4` | GitLab REST API 基地址（包含 API 版本路径） |
| `GITLAB_API_ALLOWED_HOSTS` | 空 | 自定义 API 主机白名单，逗号分隔；默认仅允许 `gitlab.com` |
| `GITLAB_TOKEN` | 空 | 可选默认令牌；`repositoryToken` 优先 |
| `COVERAGE_GIT_TIMEOUT_SECONDS` | `30` | 单次 Git API 请求超时，最大 300 秒 |
| `COVERAGE_MAX_GIT_RESPONSE_BYTES` | `52428800` | 单个 Git API 响应大小上限 |

GitLab provider 依次调用：

1. `GET /projects/{url-encoded-project}/repository/commits/{source}` 解析 source SHA；
2. `GET /projects/{url-encoded-project}/repository/commits/{target}` 解析 target SHA；
3. `GET /projects/{url-encoded-project}/repository/compare?from={targetSha}&to={sourceSha}`；
4. 校验响应 `commit.id` 等于固定 source SHA；如响应包含 `base_commit.id`，校验其等于固定 target SHA。GitLab 的 `baselineSha` 记录固定 target SHA。

### 出站安全与不支持场景

- Git API 地址只能来自部署配置，不接受上传字段中的 URL；`repository` 必须是严格校验后的项目路径，`source`/`target` 必须是合法 Git 引用并在 URL 中编码。
- 默认只允许各 provider 的官方 HTTPS 主机。自定义主机必须加入对应 `*_ALLOWED_HOSTS`；HTTP 仅在显式设置 `COVERAGE_ALLOW_INSECURE_LOOPBACK_HTTP=true` 且主机为回环地址时允许，用于本地联调。
- 出站 `HttpClient` 禁用自动重定向和 Cookie，防止被重定向到未验证地址。
- 先解析并固定 source/target SHA，再请求 compare；避免分支在两次 API 请求之间移动导致旧 diff 与新 SHA 错配。
- GitHub/GitLab 响应出现 `Link: rel="next"`、`X-Next-Page`、`X-Total-Pages > 1`、截断/超时标志、GitHub 300 文件上限、缺失 patch、过大/折叠 diff 或无法验证的响应 SHA 时，不尝试猜测结果，直接记录错误并判为不可判定。

## Cobertura 解析与路径映射

Cobertura 解析只使用 `System.Xml`，禁用 DTD 和外部实体解析，读取 `class/@filename` 与 `line/@number`、`line/@hits`。同一文件同一行出现多次时保留最大命中数。

路径规范化规则：

- 统一将 Windows `\` 转为 `/`，去掉 Windows 盘符和多余斜杠；
- 如果配置了 `pathPrefix`（multipart 字段优先于 `COVERAGE_PATH_PREFIX`），先剥离匹配的前缀；
- 仍为绝对路径时，支持剥离 `/src/` 与 `/app/` 容器/构建根前缀；
- 规范化后的路径必须是仓库相对路径，不能包含 `..` 或无效段；
- 与 diff 路径执行**区分大小写的精确匹配**。没有后缀匹配、没有大小写不敏感兜底，避免 Linux 或大小写冲突仓库中的错误归因。

任何无法映射的 Cobertura 文件、空报告、无效 XML、任何未在 Cobertura 中精确匹配到的改动文件（包括扩展名不在 XML 中的文件）都会记录错误并将整个结果判为不可判定。当前没有静默忽略列表；如果后续需要忽略文档或生成文件，应增加显式且可审计的范围/排除配置。

`ChangeCoverageCalculator` 只统计 diff 中新增行（`+` 行，修改行同样表现为新文件中的 `+` 行）在 Cobertura 中可执行的行；删除行（`-`）不统计。返回 `changedLines`、`coveredChangedLines`、`uncoveredChangedLines`、`coverageRate`、`unmappedCoverageFiles`、`uncoveredFiles`、`uncoveredLines` 和 `errors`。

`coverageRate` 是 `[0, 1]` 区间的小数比例，不是百分数；`0` 表示可确定且全部未覆盖，`null` 表示不可判定或存在错误，不能用 `0` 代替。

## 可信结论规则

一次比较要同时满足下列条件，才会输出 `status: "completed"`、`trusted: true` 和数值 `coverageRate`：

1. `buildSha` 是完整 commit SHA，且等于 source 引用解析出的实际 SHA；
2. target 实际 SHA、比较基线 SHA（GitHub 为 `merge_base_commit.sha`，GitLab 为固定 target SHA）完整且可验证；
3. provider、repository、source、target 完整且合法；
4. Git diff 完整、没有分页/截断/缺 patch，且响应 SHA 与固定请求 SHA 一致；
5. Cobertura 非空、没有解析/路径错误，所有有新增行的 diff 文件都精确映射；
6. 至少有一个可执行变更行，且存在独立的可信构建来源证明。

最终报告记录 runId、source、target、provider、repository、buildSha、sourceSha、targetSha、baselineSha、mergeBaseSha（provider 提供时）、changedFiles、覆盖率、未覆盖文件/行、errors 和 generatedAt。

**关于镜像内容证明：** `buildSha` 来自镜像配置，`buildSha == source 实际 SHA` 只验证了两处声明一致，不能证明运行中的镜像确实由该 commit 无篡改地构建。`buildSha` 只有在可信构建流水线产生并验证了来源证明时才有额外意义，例如 CI 签名证明、SLSA attestation、镜像签名/平台 attestation 与镜像 digest 的绑定。

当前版本提供 `IBuildProvenanceVerifier` 扩展点，但内置的 `UnconfiguredBuildProvenanceVerifier` 采用 fail-closed 策略：没有接入独立可信构建证明时，即使 diff 和覆盖率计算本身都正确，也会在 `errors` 中记录原因，输出 `status: "undetermined"`、`trusted: false`、`coverageRate: null`，不发布可信覆盖率。接入方应在 `Program.cs` 中替换该注册，使用独立可信的构建证明验证器。

空报告、路径不匹配、缺失/截断 diff、SHA 不一致等任何比较错误都会保持 `coverageRate: null`。

## 报告访问与结果

比较完成后，`GET /api/coverage/runs/{runId}` 返回状态、上传元数据和 `result`。`GET /api/coverage/runs/{runId}/report.html` 返回自行生成的简单 HTML；JSON 结果保存在 `runs/{runId}/result.json`。HTML 中所有动态值都会进行 HTML 编码。

结果 JSON 主要字段包括：

```json
{
  "runId": "...",
  "status": "undetermined",
  "trusted": false,
  "buildProvenanceVerified": false,
  "source": "feature/x",
  "target": "main",
  "provider": "github",
  "repository": "owner/repo",
  "buildSha": "...",
  "sourceSha": "...",
  "targetSha": "...",
  "baselineSha": "...",
  "changedFiles": ["..."],
  "changedLines": 4,
  "coveredChangedLines": 2,
  "uncoveredChangedLines": 2,
  "coverageRate": null,
  "coverageRateUnit": "ratio",
  "unmappedCoverageFiles": [],
  "uncoveredFiles": ["..."],
  "uncoveredLines": [{ "file": "...", "line": 9, "hits": 0 }],
  "errors": ["..."],
  "generatedAt": "2026-12-18T00:00:00+00:00"
}
```

## 通知配置

通知只在 compare 完成后发送，且每个渠道都必须显式开启；默认全部关闭。通知内容只包含运行元数据、覆盖率状态/数值、错误数量和报告路径，不包含 `repositoryToken`、Git 令牌或 SMTP 密码。

### 邮件（`System.Net.Mail`）

| 环境变量 | 默认值 | 说明 |
| --- | --- | --- |
| `COVERAGE_NOTIFY_EMAIL_ENABLED` | `false` | 设为 `true`/`1`/`yes`/`on` 才发送 |
| `COVERAGE_NOTIFY_EMAIL_HOST` | 空 | SMTP 主机 |
| `COVERAGE_NOTIFY_EMAIL_PORT` | `25` | SMTP 端口 |
| `COVERAGE_NOTIFY_EMAIL_FROM` | 空 | 发件地址 |
| `COVERAGE_NOTIFY_EMAIL_TO` | 空 | 收件地址，逗号或分号分隔 |
| `COVERAGE_NOTIFY_EMAIL_USERNAME` | 空 | 可选 SMTP 用户名 |
| `COVERAGE_NOTIFY_EMAIL_PASSWORD` | 空 | 可选 SMTP 密码 |
| `COVERAGE_NOTIFY_EMAIL_ENABLE_SSL` | `false` | 是否启用 `SmtpClient.EnableSsl` |

### 钉钉 Webhook

| 环境变量 | 默认值 | 说明 |
| --- | --- | --- |
| `COVERAGE_NOTIFY_DINGTALK_ENABLED` | `false` | 显式开启 |
| `COVERAGE_NOTIFY_DINGTALK_WEBHOOK` | 空 | Webhook URL，允许主机 `oapi.dingtalk.com` |
| `COVERAGE_NOTIFY_DINGTALK_SECRET` | 空 | 可选加签密钥，使用 HMAC-SHA256 追加 `timestamp`/`sign` |

### 企业微信 Webhook

| 环境变量 | 默认值 | 说明 |
| --- | --- | --- |
| `COVERAGE_NOTIFY_WECOM_ENABLED` | `false` | 显式开启 |
| `COVERAGE_NOTIFY_WECOM_WEBHOOK` | 空 | Webhook URL，允许主机 `qyapi.weixin.qq.com` |

共享通知配置：

| 环境变量 | 默认值 | 说明 |
| --- | --- | --- |
| `COVERAGE_NOTIFY_TIMEOUT_SECONDS` | `10` | 通知请求超时 |
| `COVERAGE_NOTIFY_ALLOWED_HOSTS` | 空 | 自定义 webhook 主机白名单，逗号分隔 |
| `COVERAGE_PUBLIC_BASE_URL` | 空 | 通知中报告链接的公开基地址；未配置时使用相对路径 |

Webhook 与 Git API 同样禁用重定向；webhook URL 默认必须为 HTTPS，本地回环 HTTP 需要显式设置 `COVERAGE_ALLOW_INSECURE_LOOPBACK_HTTP=true`。钉钉/企业微信返回非零 `errcode`/`code` 也视为失败。

通知渠道失败只会把 `Notification (<channel>) failed: ...` 追加到结果 `errors`，不会覆盖状态、`trusted` 或已经确定的覆盖率判断；注意若先前比较本身就有错误，`coverageRate` 仍保持 `null`。

## 配置汇总

| 环境变量 | 说明 |
| --- | --- |
| `COVERAGE_STORAGE_ROOT` | 本地文件存储根目录 |
| `COVERAGE_S3_ENDPOINT` / `COVERAGE_S3_BUCKET` / `COVERAGE_S3_REGION` / `COVERAGE_S3_ACCESS_KEY_ID` / `COVERAGE_S3_SECRET_ACCESS_KEY` | S3 兼容存储必填配置；全部设置后启用 `S3ArtifactStore` |
| `COVERAGE_S3_PREFIX` / `COVERAGE_S3_ADDRESSING_STYLE` / `COVERAGE_S3_SESSION_TOKEN` / `COVERAGE_S3_ALLOW_INSECURE_LOOPBACK_HTTP` | S3 可选配置 |
| `COVERAGE_DISPATCHER_API_KEY` | 入站 `X-API-Key` 密钥；空则不鉴权 |
| `COVERAGE_UPLOAD_API_KEY` | sidecar 侧上传密钥，与 dispatcher 密钥匹配时对接 |
| `COVERAGE_PATH_PREFIX` | 默认 Cobertura 路径前缀 |
| `COVERAGE_MAX_UPLOAD_BYTES` | 上传文件大小上限，默认 50 MiB |
| `COVERAGE_ALLOW_INSECURE_LOOPBACK_HTTP` | 仅本地联调允许回环 HTTP 出站 |
| `COVERAGE_PUBLIC_BASE_URL` | 通知中的报告公开地址 |
| `GITHUB_API_BASE` / `GITHUB_TOKEN` / `GITHUB_API_ALLOWED_HOSTS` | GitHub 配置 |
| `GITLAB_API_BASE` / `GITLAB_TOKEN` / `GITLAB_API_ALLOWED_HOSTS` | GitLab 配置 |
| `COVERAGE_GIT_TIMEOUT_SECONDS` / `COVERAGE_MAX_GIT_RESPONSE_BYTES` | Git 请求限制 |
| `COVERAGE_NOTIFY_*` | 各通知渠道开关和参数，详见上节 |

## 手工验证

先构建项目：

```bash
dotnet build src/Coverage.Dispatcher/Coverage.Dispatcher.csproj
```

选择一个终端启动服务（以下示例使用本地回环地址和 API key）：

```bash
cd src/Coverage.Dispatcher
export COVERAGE_STORAGE_ROOT=/tmp/coverage-dispatcher-data
export COVERAGE_DISPATCHER_API_KEY='local-test-key'
dotnet run --urls http://127.0.0.1:5080
```

健康检查可匿名访问：

```bash
curl -fsS http://127.0.0.1:5080/health
```

在另一个终端上传 `fixtures/cobertura.xml`。下面的 `repository`、`source`、`target` 和 `buildSha` 应替换成可访问的真实 GitHub 仓库、分支和完整 commit SHA；`buildSha` 必须等于 `source` 解析出的 SHA：

```bash
export DISPATCHER_URL=http://127.0.0.1:5080
export DISPATCHER_API_KEY='local-test-key'
export REPOSITORY='OWNER/REPO'
export SOURCE_REF='feature/coverage-demo'
export TARGET_REF='main'
export BUILD_SHA='<40位完整source commit SHA>'

RUN_ID=$(
  curl -fsS -X POST "$DISPATCHER_URL/api/coverage/ingest" \
    -H "X-API-Key: $DISPATCHER_API_KEY" \
    -F "file=@fixtures/cobertura.xml" \
    -F "serviceUk=coverage-sample-api" \
    -F "reportType=incremental" \
    -F "env=dev" \
    -F "instanceId=local-1" \
    -F "fileName=cobertura.xml" \
    -F "provider=github" \
    -F "repository=$REPOSITORY" \
    -F "source=$SOURCE_REF" \
    -F "target=$TARGET_REF" \
    -F "buildSha=$BUILD_SHA" \
    -F "issueKey=TASK-123" \
    -F 'pathPrefix=C:\agent\_work\1\s' \
    -F "repositoryToken=<可选，不会落盘>" |
  sed -E 's/.*"runId":"([a-f0-9]+)".*/\1/'
)

curl -fsS -X POST "$DISPATCHER_URL/api/coverage/runs/$RUN_ID/compare" \
  -H "X-API-Key: $DISPATCHER_API_KEY"

curl -fsS "$DISPATCHER_URL/api/coverage/runs/$RUN_ID" \
  -H "X-API-Key: $DISPATCHER_API_KEY"

curl -fsS "$DISPATCHER_URL/api/coverage/runs/$RUN_ID/report.html" \
  -H "X-API-Key: $DISPATCHER_API_KEY" \
  -o /tmp/coverage-dispatcher-report.html
```

`fixtures/unified.diff` 是对应的 unified diff 样例，用于描述新增/修改行提取和删除行排除的预期：其中 `GreetingService.cs` 的第 8、9 行和新增的 `HealthText.cs` 第 5 行是示例可执行变更行。仓库自带的 `fixtures/cobertura.xml` 精确映射这些路径，并演示 Windows 路径、`/src/`、`/app/` 前缀。

当前内置的 `UnconfiguredBuildProvenanceVerifier` 会让上述真实端到端结果保持 `status: "undetermined"`、`trusted: false`、`coverageRate: null`，并在 `errors` 中说明缺少独立可信构建证明；这是有意采用的 fail-closed 行为。若需要验证可信覆盖率，必须在集成部署中提供经过验证的 `IBuildProvenanceVerifier` 实现并替换 `Program.cs` 中的注册。

## 当前限制

- OSS 和自建对象存储只有 `IArtifactStore` 接口，未实现内置适配器；S3 兼容存储由 `S3ArtifactStore` 提供。
- 未内置独立镜像/构建证明验证器；默认不发布可信覆盖率。
- 不支持分页或截断的 compare 响应，检测到后直接标记不可判定。
- 不提供隐式文件忽略规则；任何未映射的 diff 文件都会让结果不可判定。
- ingest 不自动触发 compare；必须显式调用 compare 接口。
- 当前持久化使用本地文件系统，比较并发锁是进程内的；多实例共享存储时需要额外的分布式协调与对象存储一致性设计。
