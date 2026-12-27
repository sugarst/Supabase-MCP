# 生成只读投影

公共工具项目排除本目录的 C# 文件。以审批目录和受限连接生成新的隔离目录，复核投影、主键、操作与源文件，独立记录 projection.json 的 SHA-256。发布命令使用独立审批值校验所有源文件。无业务时直接发布 GenericMcp.Host。

```powershell
dotnet run --project tools/GenericMcp.Generator -- --catalog $catalog --output $newFolder
./tools/GenericMcp.Generator/Publish-Projection.ps1 -Source $newFolder -Catalog $catalog -ApprovedSha256 $approval -Destination $newPublish
```
