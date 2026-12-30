# DotNet-Devops-Infra

[Sidecar](src/Coverage.Sidecar/README.md) 在业务容器中采集 Cobertura XML。[Dispatcher](src/Coverage.Dispatcher/README.md) 以 `serviceUk~env~issueKey` 唯一标识最新快照，在存储根目录保存 `{name}.xml`、`{name}.json`，比较后生成 `{name}.html`。重复上传同一组三字段会替换旧快照并清除旧结果；升级后旧 `runs/` 与历史索引不会迁移，必须重新上传快照。

## GitHub Actions

| 工作流 | 触发方式 | 产物 |
| --- | --- | --- |
| [Coverage CI](.github/workflows/pr-ci.yml) | PR、合并队列、推送到 `main` 或 `ci/**` | Release 构建、单元测试、模拟 GitHub 比较和真实容器上传验证。镜像仅在 runner 本地使用 |
| [Build coverage base image](.github/workflows/build-coverage-image.yml) | 手动输入 [Runtime 标签](dockerimage/README.md)，主版本从 10 开始，例如 `10.0`、`10.0-rc1`、`11.0`、`11.0-rc1` | `18790997531/dotnet-runtime-coverage:<tag>`，内含 Sidecar，底层 .NET 版本由 Dockerfile 指定，当前为 .NET 10 |
| [Build and Push Coverage Dispatcher Docker Image](.github/workflows/build-dispatcher-image.yml) | 从 `main` 手动输入新版本 | `18790997531/coverage-dispatcher:<tag>`，供内网部署 |

Dispatcher 工作流使用仓库的 `DOCKERHUB_TOKEN`，需要对目标仓库有推送权限。工作流合入默认分支后，在 Actions 中选中对应工作流，点击 **Run workflow**，选择 `main` 并输入新版本，例如 `1.0.0`。检查通过后会构建 `linux/amd64` 镜像，在同一镜像中验证 XML 上传、落盘和下载，然后只推送指定版本。工作流会检查版本是否已存在，不更新 `latest`。

部署时从运行摘要复制带摘要值的 `COVERAGE_DISPATCHER_IMAGE`，按 [Dispatcher 部署说明](src/Coverage.Dispatcher/README.md#docker-部署和大容量挂载) 拉取镜像。内网服务器无需源代码或 .NET SDK。本地开发可按 [上传联调](demo/coverage-sample/README.md#本地上传联调) 从源码构建，不依赖已发布镜像。
