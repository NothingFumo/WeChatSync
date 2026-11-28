# 同步 API 采用手动 Bearer 拦截(Ktor 3 认证插件实测失效)

Ktor 3.2 的 `Authentication` 插件 + `authenticate("sync")` 路由块在实测中不拦截任何请求:
provider 的认证 lambda 从未被调用,无 token 请求仍进入路由处理(经集成测试与日志双重确认,
`AuthenticationRouteSelector` 返回 Transparent,拦截依赖 `AuthenticationInterceptors` 插件,
但该插件安装后仍未触发认证)。为行为直白可控,改为路由级手动拦截:
`route("/api/sync")` 挂 `intercept(ApplicationCallPipeline.Call)`,比对 `Authorization: Bearer <token>`,
失败返回 401。网页端 `/api/web/*` 同模式,登录/初始化端点豁免。

- **Status**: accepted
- **Considered Options**: Ktor `Authentication` 插件(bearer provider,实测失效);JWT 插件(重,无状态服务无此需求);手动拦截(采纳)。
- **Consequences**: 认证逻辑显式可见,不依赖框架魔法;框架修复后可平滑迁回标准实现。
