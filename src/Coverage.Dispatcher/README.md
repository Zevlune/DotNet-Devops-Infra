# Coverage Dispatcher

`Coverage.Dispatcher` 是一个只依赖 ASP.NET Core 和 .NET 基础类库的 `net10.0` 后台服务，负责接收原始 Cobertura 快照、读取 Git 变更、计算变更行覆盖率、生成最终 HTML/JSON 报告并按配置发送通知。

## 项目结构

Dispatcher 在仓库根解决方案 `Coverage.sln` 中按职责拆分为以下项目，同时包含 `Coverage.Sidecar`：

- `src/Coverage.Dispatcher`：Web Host，负责 API 端点与依赖注入组装。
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

## 从运行中的 Sidecar 生成 GitHub 增量报告

先按下方 Docker 部署说明启动 Dispatcher。示例假设 CI 已给业务容器注入实际构建的完整提交号 `COVERAGE_BUILD_SHA` 和容器能访问的完整 `COVERAGE_UPLOAD_URL`。如果没有注入 SHA，可以在快照请求里传 `buildSha`。基础镜像里包含 Sidecar，更新 Sidecar 后先重建基础镜像，再重建业务镜像。

在业务请求或测试完成后调用一次 Sidecar。示例中的服务名应与采集 session ID 一致。已配置 `COVERAGE_UPLOAD_URL` 时，可省略下面的 `uploadUrl`，也可显式传入相同地址；未配置时必须在请求中提供完整上传地址。本地仅验证上传和存储可用[联调配置](../../demo/coverage-sample/README.md#本地上传联调)。

```bash
curl -fsS http://127.0.0.1:6200/coverage \
  -H 'Content-Type: application/json' \
  -d '{
    "uploadUrl":"https://coverage.example.com/api/coverage/ingest",
    "serviceUk":"coverage-sample","env":"dev","issueKey":"REQ-123",
    "reportType":"incremental"
  }'
```

保留返回的 `runId`。Sidecar 在容器内的 `/coverage/snapshots/` 创建累计快照，成功上传后删除临时文件，失败时保留已生成的文件。它不会清零采集计数。需求标识用于关联快照，不能隔离同一 session 中不同测试的命中记录。要按单次测试统计，请使用独立 session。

然后由 CI 或 DevOps 指定需求对应的 GitHub 仓库与 PR 号。把示例值替换成实际值。这里的 `repositorySubdirectory` 仅用于从子目录独立构建的 demo，仓库根目录构建通常省略。

```bash
export DISPATCHER_URL=https://coverage.example.com
curl -fsS "$DISPATCHER_URL/api/coverage/compare" \
  -H 'Content-Type: application/json' \
  -d '{
    "issueKey":"REQ-123","serviceUk":"coverage-sample","env":"dev",
    "repository":"org/repo","pullRequestNumber":7,
    "repositorySubdirectory":"demo/coverage-sample"
  }' -o comparison.json

REPORT_PATH=$(python3 -c 'import json; print(json.load(open("comparison.json"))["reportUrl"])')
curl -fsS "$DISPATCHER_URL$REPORT_PATH" -o report.html
```

- 按 `issueKey`、`serviceUk`、`env` 区分大小写精确查询，默认读取最后接收且带构建 SHA 的快照。建议 CI 额外传 `buildSha`，选择该提交下最新一份快照。找不到返回 404。每次只比较一个 PR 和一份快照，不会根据需求文字搜索 PR 或合并多个实例。
- 重算时只调用 Dispatcher。它重读已存 XML 并重新向 GitHub 取数，PR 和分支可能已经变化。需要固定版本时用完整提交 SHA 指定 `source` 和 `target`。同一个 run 的 HTML 和 JSON 由最后一次比较覆盖。
- 旧版 Sidecar 缺少需求号或 SHA 时，第一次向 `POST /api/coverage/runs/{runId}/compare` 提交上面的 JSON 并补齐 `buildSha`。绑定后建立索引，已有的需求、服务、环境和构建不能改。已保存比较参数后，可以向同一地址发送空 POST 重算。
- 返回的 `result.observedCoverageRate` 是已核对源码版本、差异及路径后计算的参考比例，0.5 即 50%。默认未接入独立构建来源证明，`trusted=false`、`status=undetermined`、`coverageRate=null`。门禁必须检查 `trusted`。当参考值也为空时，查看 `result.errors` 和 `result.unmappedCoverageFiles`。

## 接口

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| `GET` | `/health` | 进程健康检查，不检查 Git、存储或通知依赖 |
| `POST` | `/api/coverage/ingest` | 接收原始 Cobertura multipart 上传，返回 `runId` |
| `POST` | `/api/coverage/compare` | 按需求、服务、环境和可选构建 SHA 找快照并比较 |
| `POST` | `/api/coverage/runs/{runId}/compare` | **显式触发**一次比较并同步返回结果 |
| `GET` | `/api/coverage/runs/{runId}` | 查询状态、元数据和比较结果 |
| `GET` | `/api/coverage/runs/{runId}/report.html` | 返回生成的 HTML 报告 |
| `GET` | `/api/coverage/runs/{runId}/coverage.xml` | 读取已保存的原始 Cobertura XML |

上传后需要显式触发比较。比较同步返回结果，完成后按配置通知。同一个 run 并发比较返回 409，找不到快照返回 404。省略的参数沿用上次配置，`repositoryToken` 仅在当前进程内存中保存。

手工比较分支或提交时传入以下字段，省略 `pullRequestNumber`。通过 `/api/coverage/compare` 调用还需提供服务与环境，通过 runId 调用可复用已有身份。

```json
{
  "provider": "github",
  "repository": "owner/repository",
  "source": "feature/coverage",
  "serviceUk": "coverage-sample",
  "env": "dev",
  "target": "main",
  "buildSha": "<40位完整source commit SHA>",
  "issueKey": "TASK-123",
  "pathPrefix": "/app",
  "repositoryToken": "<可选令牌>"
}
```

### 服务访问范围

Dispatcher 面向内网提供服务，所有入口均免鉴权，任何能连通服务地址的人都可以上传快照、发起比较、查询状态并下载 XML 与 HTML 报告。请通过内网边界、防火墙或反向代理限制来源，不要直接暴露到公网。

Sidecar 配置 `COVERAGE_UPLOAD_URL` 后即固定唯一上传目标，请求可省略 `uploadUrl`，也可显式传入但必须与该完整地址一致；未配置时，请求必须提供完整 HTTP 或 HTTPS 上传地址。Sidecar 的 6200 端口应仅开放给可信调用方。

## 上传协议

`POST /api/coverage/ingest` 只接受 `multipart/form-data`，字段如下：

| 字段 | 必填 | 说明 |
| --- | --- | --- |
| `file` | 是 | 原始 Cobertura XML 文件；dispatcher 原样保存 |
| `serviceUk` | 否 | 服务标识；Sidecar 当前发送的字段 |
| `reportType` | 否 | 报告类型元数据，例如 `full` / `incremental` |
| `env` | 否 | 环境标识，来自 Sidecar 请求体 |
| `instanceId` | 否 | 实例标识，可由其他上传客户端提供 |
| `fileName` | 否 | 原始文件名元数据；存储路径不使用该值 |
| `provider` | 手工比较时必填，PR 默认 github | `github` 或 `gitlab` |
| `repository` | 比较时必填 | `owner/repo`（GitHub）或 `group[/subgroup]/project`（GitLab），不能是 URL |
| `source` | 手工比较时必填 | 待验证的源码分支、标签或提交引用，比较前先解析为完整 SHA |
| `target` | 手工比较时必填 | 比较目标/基线分支、标签或提交引用，比较前先解析为完整 SHA |
| `buildSha` | 比较时必填 | 构建镜像配置声明的完整 Git commit SHA（40 或 64 位十六进制） |
| `issueKey` | 索引和 PR 比较必填 | 需求或工单号，与服务、环境、构建一起定位 XML |
| `pathPrefix` | 否 | 当前 run 的路径前缀；非空时覆盖 `COVERAGE_PATH_PREFIX` |
| `repositoryToken` | 否 | 仅用于本次 Git API 请求的令牌；只在进程内存中保留，不写入磁盘、结果、HTML、日志或通知 |

入站解析时读取 `serviceUk` 和 `instanceId`，并统一保存为这两个字段。查询运行状态的 JSON 使用 `serviceUk`、`instanceId`。Sidecar 从调用者提供的 JSON 读取 `serviceUk`、`env`，不会自动上传 `instanceId`。

上传成功返回：

```json
{
  "runId": "0123456789abcdef0123456789abcdef",
  "status": "received"
}
```

`repositoryToken` 优先于环境变量 `GITHUB_TOKEN` / `GITLAB_TOKEN`。进程重启后内存令牌丢失，此时应使用环境变量令牌或在 compare 请求中重新提供。Dispatcher 只将令牌放入 `Authorization: Bearer ...`（GitHub）或 `PRIVATE-TOKEN`（GitLab）请求头，不放入 URL。

## 本地存储

`COVERAGE_STORAGE_ROOT` 配置文件存储根目录；未配置时使用当前工作目录下的 `coverage-data`。每个 run 的文件结构为：

```text
runs/{runId}/coverage.xml
runs/{runId}/metadata.json
runs/{runId}/state.json
runs/{runId}/result.json
runs/{runId}/report.html
```

`coverage.xml` 在 ingest 后会一直保留，compare 成功或失败都不会删除。重复调用同一个 `runId` 的 compare 会复用这个 XML。每次 Sidecar 重新上传都会生成新的 `runId` 和独立目录。使用 `GET /api/coverage/runs/{runId}/coverage.xml` 可以核对 Dispatcher 当前保存的原始文件。

索引位于同一存储根目录的 `index/snapshots/{前两位}/{哈希}.json`，仅保存 runId 与接收时间。每份完整身份的快照更新三字段和指定 SHA 两种索引，无需扫描全部历史目录。备份或迁移时一起保留 `runs/` 和 `index/`。索引写入与比较锁仅在单进程内协调，请部署单实例。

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

PR 模式先查询 `GET /repos/{owner}/{repo}/pulls/{number}`，确认仓库、状态和构建 SHA。私有仓库的令牌需有读取 PR 和仓库内容的权限。

| 快照对应的版本 | 比较方式 |
| --- | --- |
| 开放 PR 的 head | 使用 head 和 base 对应的提交，按 merge-base 统计 |
| 开放 PR 的测试合并提交 | 核实两个父提交分别为 base 和 head，比较合并结果与第一父提交 |
| 已合并的双亲提交或对应原 head | 校验第二父提交为 PR head，用第一父提交定位合并前的目标版本，源为实际构建版本 |
| 已合并的单亲提交 | 仅当 PR 有一个提交且构建为合并结果时自动处理。多个提交的 squash 或 rebase 请手工指定改动前后的完整 SHA |

已关闭未合并、提交不匹配或父提交不明确时不提供参考比例。PR 比较与手工比较都继续执行以下步骤。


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
- 如果 compare 请求设置了 `repositorySubdirectory`，在规范化的 XML 路径前补上仓库子目录。例如 `/src/src/CoverageSample.Api/GreetingService.cs` 经默认规则去除首个 `/src/` 后，补上 `demo/coverage-sample` 即得到仓库路径。该选项不排除其他文件。
- 与 diff 路径执行**区分大小写的精确匹配**。没有后缀匹配、没有大小写不敏感兜底，避免 Linux 或大小写冲突仓库中的错误归因。

任何无法映射的 Cobertura 文件、空报告、无效 XML、任何未在 Cobertura 中精确匹配到的改动文件（包括扩展名不在 XML 中的文件）都会记录错误并将整个结果判为不可判定。当前没有静默忽略列表；如果后续需要忽略文档或生成文件，应增加显式且可审计的范围/排除配置。

`ChangeCoverageCalculator` 只统计 diff 中新增行（`+` 行，修改行同样表现为新文件中的 `+` 行）在 Cobertura 中可执行的行；删除行（`-`）不统计。返回 `changedLines`、`coveredChangedLines`、`uncoveredChangedLines`、`coverageRate`、`unmappedCoverageFiles`、`uncoveredFiles`、`uncoveredLines` 和 `errors`。

`coverageRate` 是 `[0, 1]` 区间的小数比例，不是百分数；`0` 表示可确定且全部未覆盖，`null` 表示不可判定或存在错误，不能用 `0` 代替。

## 可信结论规则

一次比较要同时满足下列条件，才会输出 `status: "completed"`、`trusted: true` 和数值 `coverageRate`：

1. `buildSha` 是完整 commit SHA，且等于 source 引用解析出的实际 SHA；
2. target 实际 SHA、比较基线 SHA（GitHub 为 `merge_base_commit.sha`，GitLab 为固定 target SHA）完整且可验证；
3. provider、repository 完整，且 PR 已解析或 source、target 合法；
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
  "observedCoverageRate": 0.5,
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
| `COVERAGE_PATH_PREFIX` | 默认 Cobertura 路径前缀 |
| `COVERAGE_MAX_UPLOAD_BYTES` | 上传文件大小上限，默认 50 MiB |
| `COVERAGE_ALLOW_INSECURE_LOOPBACK_HTTP` | 仅本地联调允许回环 HTTP 出站 |
| `COVERAGE_PUBLIC_BASE_URL` | 通知中的报告公开地址 |
| `GITHUB_API_BASE` / `GITHUB_TOKEN` / `GITHUB_API_ALLOWED_HOSTS` | GitHub 配置 |
| `GITLAB_API_BASE` / `GITLAB_TOKEN` / `GITLAB_API_ALLOWED_HOSTS` | GitLab 配置 |
| `COVERAGE_GIT_TIMEOUT_SECONDS` / `COVERAGE_MAX_GIT_RESPONSE_BYTES` | Git 请求限制 |
| `COVERAGE_NOTIFY_*` | 各通知渠道开关和参数，详见上节 |

## 可重复的本地验证

在仓库根目录执行以下命令。烟测用 Python 3 标准库在回环端口模拟 GitHub，启动真实 Dispatcher 并在上传后重启，覆盖按构建选择、已合并 PR、旧快照补绑和错误路径等情况。

```bash
dotnet build Coverage.sln
dotnet test Coverage.sln --no-build
python3 tests/dispatcher_smoke.py src/Coverage.Dispatcher/bin/Debug/net10.0/Coverage.Dispatcher.dll
```

## 手工验证

先构建项目：

```bash
dotnet build src/Coverage.Dispatcher/Coverage.Dispatcher.csproj
```

选择一个终端启动服务（以下示例使用本地回环地址）：

```bash
cd src/Coverage.Dispatcher
export COVERAGE_STORAGE_ROOT=/tmp/coverage-dispatcher-data
dotnet run --urls http://127.0.0.1:5080
```

健康检查：

```bash
curl -fsS http://127.0.0.1:5080/health
```

在另一个终端上传 `fixtures/cobertura.xml`。下面的 `repository`、`source`、`target` 和 `buildSha` 应替换成可访问的真实 GitHub 仓库、分支和完整 commit SHA；`buildSha` 必须等于 `source` 解析出的 SHA：

```bash
export DISPATCHER_URL=http://127.0.0.1:5080
export REPOSITORY='OWNER/REPO'
export SOURCE_REF='feature/coverage-demo'
export TARGET_REF='main'
export BUILD_SHA='<40位完整source commit SHA>'

RUN_ID=$(
  curl -fsS -X POST "$DISPATCHER_URL/api/coverage/ingest" \
    -F "file=@fixtures/cobertura.xml" \
    -F "serviceUk=coverage-sample" \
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
    -F "repositoryToken=${GITHUB_TOKEN:-}" |
  sed -E 's/.*"runId":"([a-f0-9]+)".*/\1/'
)

curl -fsS -X POST "$DISPATCHER_URL/api/coverage/runs/$RUN_ID/compare"

curl -fsS "$DISPATCHER_URL/api/coverage/runs/$RUN_ID"

curl -fsS "$DISPATCHER_URL/api/coverage/runs/$RUN_ID/report.html" -o /tmp/coverage-dispatcher-report.html
```

`fixtures/unified.diff` 是对应的 unified diff 样例，用于描述新增/修改行提取和删除行排除的预期：其中 `GreetingService.cs` 的第 8、9 行和新增的 `HealthText.cs` 第 5 行是示例可执行变更行。仓库自带的 `fixtures/cobertura.xml` 精确映射这些路径，并演示 Windows 路径、`/src/`、`/app/` 前缀。

## Docker 部署和大容量挂载

将仓库根目录的 [docker-compose.dispatcher.yml](../../docker-compose.dispatcher.yml) 放到内网服务器。该文件只运行已发布镜像。先在 [GitHub Actions](../../README.md#github-actions) 完成发布，使用运行摘要中给出的 `COVERAGE_DISPATCHER_IMAGE`，或将下面示例中的版本替换为实际发布的标签。存储目录映射到容器内的 `/var/lib/coverage-dispatcher`。

```bash
export COVERAGE_DISPATCHER_IMAGE=18790997531/coverage-dispatcher:1.0.0
export COVERAGE_STORAGE_ROOT_DIR=/mnt/coverage-dispatcher
# 按需预先通过部署环境注入只读 GITHUB_TOKEN
docker compose -f docker-compose.dispatcher.yml pull
docker compose -f docker-compose.dispatcher.yml up -d --no-build
```

先确认大盘已经挂载且目录可写，避免文件落到系统盘。Dispatcher 面向内网提供服务，所有入口均免鉴权，任何能连通它的人都可以上传、比较、查询和下载。Compose 默认只绑定宿主机 `127.0.0.1:8080`；需要从内网其他主机访问时，将 `COVERAGE_DISPATCHER_BIND` 设为宿主机内网 IP，并通过防火墙或反向代理限制来源。不要直接暴露到公网。业务容器中的 `127.0.0.1` 指向自身。

未设置 `COVERAGE_STORAGE_ROOT_DIR` 时使用仓库根目录下的 `./coverage-data`。

容器部署后的文件路径关系如下：

```text
宿主机  /mnt/coverage-dispatcher/runs/{runId}/coverage.xml
容器内  /var/lib/coverage-dispatcher/runs/{runId}/coverage.xml
```

健康检查：

```bash
curl -fsS http://127.0.0.1:8080/health
```

当前内置的 `UnconfiguredBuildProvenanceVerifier` 会让上述真实端到端结果保持 `status: "undetermined"`、`trusted: false`、`coverageRate: null`，并在 `errors` 中说明缺少独立可信构建证明；这是有意采用的 fail-closed 行为。若需要验证可信覆盖率，必须在集成部署中提供经过验证的 `IBuildProvenanceVerifier` 实现并替换 `Program.cs` 中的注册。

## 当前限制

- OSS 和自建对象存储只有 `IArtifactStore` 接口，未实现内置适配器；S3 兼容存储由 `S3ArtifactStore` 提供。
- 未内置独立镜像/构建证明验证器；默认不发布可信覆盖率。
- 不支持分页或截断的 compare 响应，检测到后直接标记不可判定。
- 不提供隐式文件忽略规则；任何未映射的 diff 文件都会让结果不可判定。
- ingest 不自动触发 compare；必须显式调用 compare 接口。
- 当前持久化使用本地文件系统，比较并发锁是进程内的；多实例共享存储时需要额外的分布式协调与对象存储一致性设计。
