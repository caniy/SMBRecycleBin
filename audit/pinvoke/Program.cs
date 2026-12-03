using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

var path = args[0];
using var fs = File.OpenRead(path);
using var pe = new PEReader(fs);
var md = pe.GetMetadataReader();
Console.WriteLine($"程序集: {Path.GetFileName(path)}");
foreach (var handle in md.MethodDefinitions)
{
    var m = md.GetMethodDefinition(handle);
    if ((m.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) == 0) continue;
    var import = m.GetImport();
    var entry = import.Name.IsNil ? "(无 EntryPoint!)" : md.GetString(import.Name);
    var mod = import.Module.IsNil ? "?" : md.GetString(md.GetModuleReference(import.Module).Name);
    Console.WriteLine($"  P/Invoke  方法={md.GetString(m.Name)}  {mod}!{entry}");
}
// 关键类型是否保留
foreach (var th in md.TypeDefinitions)
{
    var t = md.GetTypeDefinition(th);
    var n = md.GetString(t.Name);
    if (n is "ShareConfig" or "MonitorConfig" or "ServiceRunner" or "RecycleItem")
        Console.WriteLine($"  保留类型: {md.GetString(t.Namespace)}.{n}");
}
