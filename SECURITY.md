# 安全说明

## 报告漏洞

请不要开公开 issue。用下面任一方式私下说明，我会尽快回复：

- 邮件：`geimg-security@lumkfs.cn`   <!-- secret-scan: allow 公开的安全联系邮箱 -->
- 或仓库的 Security → Report a vulnerability（GitHub 私密上报）

请附：复现步骤、影响范围、你希望的署名方式。

## 本仓库的安全边界（设计如此，不是遗漏）

1. **不含任何服务端信息。** 没有地址、没有接口路径、没有凭证。
   联网能力由 exe 同目录的补丁（`GE_IMG_Tool.Cloud.dll`）提供，补丁是私有分发的。
2. **补丁加载器做得很窄。** 只从两个固定位置读取（`GE_IMG_Tool.Cloud.dll`、
   `plugins\GE_IMG_Tool.Cloud.dll`），或由环境变量 `GEIMG_CLOUD_PLUGIN` 指定；
   只认实现了 `ICloudPlugin` 的类型，且契约版本必须与宿主一致；
   失败一律降级为离线并写日志，不会半路抛异常。它**不扫描目录、不按名字模糊匹配**。
3. **加载外部 DLL 本身是代码执行面。** 这是"补丁"这个需求的固有代价：
   能读你 exe 目录的人也能换掉那个 DLL。请只从可信来源获取补丁，
   并优先放在**不可被普通用户写入**的目录（例如 `%ProgramFiles%` 下的安装目录）。
4. **客户端的判定一律不可信。** 配额、设备归属、对象 ID 分配都在服务端核；
   改客户端只能改到"界面显示"，拿不到额度。

## 提交前自查

仓库里带了一个本地扫描器：

```powershell
powershell -ExecutionPolicy Bypass -File scripts/check-no-secrets.ps1
```

它会扫域名/IP、`/api/` 路径、认证头、疑似密钥与私钥块。建议装成提交前钩子：

```powershell
powershell -ExecutionPolicy Bypass -File scripts/install-hooks.ps1
```

> 已经提交过的东西删掉也没用——它会留在历史里。真发生了要重写历史
> （`git filter-repo`），并假设它已经泄露。
