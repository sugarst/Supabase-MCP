# 生成只读投影

公共工具项目排除本目录的 C# 文件。以审批目录和受限连接生成新的隔离目录，复核投影、主键、操作与源文件，独立记录 projection.json 的 SHA-256。发布命令使用独立审批值校验所有源文件。无业务时直接发布 GenericMcp.Host。

```powershell
dotnet run --project tools/GenericMcp.Generator -- --catalog $catalog --output $newFolder
./tools/GenericMcp.Generator/Publish-Projection.ps1 -Source $newFolder -Catalog $catalog -ApprovedSha256 $approval -Destination $newPublish
```

发布时先在临时目录执行 Host 自检。编译标记、表、列、操作与目录不一致时，发布失败且不会创建交付目录。独立复核已发布的 Host 时，在发布目录运行 `dotnet GenericMcp.Host.dll --verify-projection $catalog $catalogSha256`，其中 `$catalogSha256` 是获批 `generic.json` 的原始字节摘要。
