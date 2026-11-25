using System.Text;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;

if(args.Length!=2) throw new ArgumentException("Usage: Patcher INPUT_SERVICES_DLL OUTPUT_SERVICES_DLL");
if(File.Exists(args[1])) throw new IOException("Output already exists");
if(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(args[0])))!="03E598E989033D227EBD042613F4B67648F646B5DF4E881ACA95767A6422EDDF")
    throw new InvalidDataException("Unsupported PvfCode.Services.dll baseline");
using var module = ModuleDefinition.ReadModule(args[0]);
var pool = module.Types.Single(t => t.FullName == "PvfCode.Services.PvfNkpi.NewNkpiStringPool");
if (pool.Methods.Any(m => m.Name.StartsWith("Decode95Compatible"))) throw new InvalidOperationException("Patch already installed");
var decode = new MethodDefinition("Decode95CompatibleSlice", MethodAttributes.Private|MethodAttributes.Static|MethodAttributes.HideBySig, module.TypeSystem.String);
decode.Parameters.Add(new ParameterDefinition("bytes", ParameterAttributes.None, new ArrayType(module.TypeSystem.Byte)));
decode.Parameters.Add(new ParameterDefinition("offset", ParameterAttributes.None, module.TypeSystem.Int32));
decode.Parameters.Add(new ParameterDefinition("count", ParameterAttributes.None, module.TypeSystem.Int32));
pool.Methods.Add(decode);
decode.Body.InitLocals = true;
decode.Body.Variables.Add(new VariableDefinition(module.TypeSystem.String));
var il = decode.Body.GetILProcessor();
var done = il.Create(OpCodes.Ldloc_0);
var start = il.Create(OpCodes.Ldc_I4_0);
il.Append(start);
il.Emit(OpCodes.Ldc_I4_1);
il.Emit(OpCodes.Newobj, module.ImportReference(typeof(UTF8Encoding).GetConstructor(new[] { typeof(bool), typeof(bool) })!));
il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldarg_2);
var getString = module.ImportReference(typeof(Encoding).GetMethod("GetString", new[] { typeof(byte[]), typeof(int), typeof(int) })!);
il.Emit(OpCodes.Callvirt, getString);
il.Emit(OpCodes.Stloc_0); il.Emit(OpCodes.Leave, done);
var handler = il.Create(OpCodes.Pop);
il.Append(handler);
il.Emit(OpCodes.Call, module.ImportReference(typeof(CodePagesEncodingProvider).GetProperty("Instance")!.GetMethod!));
il.Emit(OpCodes.Call, module.ImportReference(typeof(Encoding).GetMethod("RegisterProvider")!));
il.Emit(OpCodes.Ldstr, "GB18030");
il.Emit(OpCodes.Call, module.ImportReference(typeof(Encoding).GetMethod("GetEncoding", new[] { typeof(string) })!));
il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldarg_2);
il.Emit(OpCodes.Callvirt, getString);
il.Emit(OpCodes.Stloc_0); il.Emit(OpCodes.Leave, done);
il.Append(done); il.Emit(OpCodes.Ret);
decode.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch) { CatchType = module.ImportReference(typeof(DecoderFallbackException)), TryStart=start, TryEnd=handler, HandlerStart=handler, HandlerEnd=done });
var all = new MethodDefinition("Decode95CompatibleBytes", MethodAttributes.Private|MethodAttributes.Static|MethodAttributes.HideBySig, module.TypeSystem.String);
all.Parameters.Add(new ParameterDefinition("bytes", ParameterAttributes.None, new ArrayType(module.TypeSystem.Byte)));
pool.Methods.Add(all);
var ai = all.Body.GetILProcessor();
ai.Emit(OpCodes.Ldarg_0); ai.Emit(OpCodes.Ldc_I4_0); ai.Emit(OpCodes.Ldarg_0); ai.Emit(OpCodes.Ldlen); ai.Emit(OpCodes.Conv_I4); ai.Emit(OpCodes.Call, decode); ai.Emit(OpCodes.Ret);
int patches=0;
foreach (string name in new[] { "V9tX6ifgC9", "cmtm2MsG49" })
{
    var method = pool.Methods.Single(m => m.Name == name);
    int getters=0, calls=0;
    foreach (var instruction in method.Body.Instructions)
    {
        if (instruction.Operand is not MethodReference target || target.DeclaringType.FullName != "System.Text.Encoding") continue;
        if (target.Name == "get_UTF8") { instruction.OpCode=OpCodes.Nop; instruction.Operand=null; getters++; }
        else if (target.Name == "GetString") { instruction.OpCode=OpCodes.Call; instruction.Operand=target.Parameters.Count==3 ? decode : all; calls++; }
    }
    if (getters != 1 || calls != 1) throw new InvalidDataException($"Unexpected decoder shape: {name}, {getters}, {calls}");
    patches++;
}
var group = module.Types.Single(t => t.FullName == "PvfCode.PvfGroup");
var refresh = group.Methods.Single(m => m.Name == "RefreshNkpiRawData");
var reopen = group.Methods.Single(m => m.Name == "ReopenNkpi");
var save = group.Methods.Single(m => m.Name == "SaveNkpiPackAsync");
var file = module.ImportReference(refresh.Body.Variables.Single(v => v.VariableType.FullName == "PvfCode.PvfFile").VariableType);
var plainInit = new MethodReference("InitPlainFile", module.TypeSystem.Void, file) { HasThis = true };
plainInit.Parameters.Add(new ParameterDefinition(new ArrayType(module.TypeSystem.Byte)));
plainInit.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
plainInit.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
var updateType = refresh.Body.Instructions.Single(i => i.Operand is MethodReference m && m.Name == "set_NewPvfDataType");
var refreshIl = refresh.Body.GetILProcessor();
var fileLocal = refresh.Body.Variables.Single(v => v.VariableType.FullName == "PvfCode.PvfFile");
// 保存已经完成后清空旧代缓存，后续按新归档的字符串表和文件索引惰性加载。
Instruction after = updateType;
foreach (var instruction in new[] {
    refreshIl.Create(OpCodes.Ldloc, fileLocal), refreshIl.Create(OpCodes.Ldnull),
    refreshIl.Create(OpCodes.Ldc_I4_0), refreshIl.Create(OpCodes.Ldc_I4_0),
    refreshIl.Create(OpCodes.Callvirt, plainInit) })
{ refreshIl.InsertAfter(after, instruction); after = instruction; }
var stringtableInit = reopen.Body.Instructions.Single(i => i.Operand is MethodReference m && m.Name == "InitStringtable");
var reopenIl = reopen.Body.GetILProcessor();
after = stringtableInit;
foreach(var instruction in new[] {reopenIl.Create(OpCodes.Ldarg_0), reopenIl.Create(OpCodes.Ldnull), reopenIl.Create(OpCodes.Call, refresh)})
{ reopenIl.InsertAfter(after, instruction); after = instruction; }
// 在名称索引后台任务启动之前完成一次切代，移除原来晚于任务启动的重复刷新。
var oldRefresh = save.Body.Instructions.Single(i => i.Operand is MethodReference m && m.Name == "RefreshNkpiRawData");
oldRefresh.OpCode = OpCodes.Pop; oldRefresh.Operand = null;
save.Body.GetILProcessor().InsertAfter(oldRefresh, Instruction.Create(OpCodes.Pop));
module.Write(args[1]);
Console.WriteLine($"Patched {patches} narrow-pool decoders and post-save cache generation transition; original pool bytes and numeric token values preserved.");
Console.WriteLine(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(args[1]))));
