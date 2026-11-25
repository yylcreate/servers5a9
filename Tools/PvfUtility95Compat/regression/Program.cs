using System.Collections;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using PvfLib;

public class QuietLogger : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if(method!.Name is "Error" or "ErrorUploadDialog") Console.WriteLine("EDITOR_ERROR: "+string.Join(" ",args??[]));
        if(method.ReturnType==typeof(string)) return args?.FirstOrDefault()?.ToString()??"";
        if(method.ReturnType==typeof(Task)) return Task.CompletedTask;
        if(method.ReturnType==typeof(void)) return null;
        return method.ReturnType.IsValueType?Activator.CreateInstance(method.ReturnType):null;
    }
}
public class Program
{
    static Assembly Services=null!,Models=null!;
    static Type Archive=null!,Pool=null!,Build=null!,FileType=null!,Group=null!,Codec=null!;
    const BindingFlags All=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
    static object? Get(object value,string property)=>value.GetType().GetProperty(property,All)!.GetValue(value);
    static void Set(object value,string property,object? data)=>value.GetType().GetProperty(property,All)!.SetValue(value,data);
    static object? Call(object? value,Type type,string name,params object?[] data)=>type.GetMethods(All).Single(m=>m.Name==name&&m.GetParameters().Length==data.Length).Invoke(value,data);
    static object NewPool()=>Activator.CreateInstance(Pool,new object?[]{null,false,false})!;
    static string Text(int id,string label)=>$"#PVF_File\n[name]\n`{label}`\n[effect number]\n{id}\n[animation]\n`passiveobject/95jp-test/fx{id}.ani`\n[create passive object]\n{id+100}\n[reference ids]\n1 2 3 1 2 3\n";
    static object NewBuild(string path,byte[] raw,int index=-1)
    {
        var b=Activator.CreateInstance(Build)!; Set(b,"FullPath",path); Set(b,"RawData",raw); Set(b,"DataType",1); Set(b,"OriginalIndex",index); Set(b,"IsUpdated",true); return b;
    }
    static object OpenGroup(string path)
    {
        object archive=Call(null,Archive,"Open",path)!;
        object pool=Get(archive,"StringPool")!;
        object group=Activator.CreateInstance(Group)!;
        var fileList=(IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string),FileType))!;
        Group.GetField("nkpiArchive",All)!.SetValue(group,archive);
        Set(group,"ContainerFormat",Enum.Parse(Models.GetType("PvfCode.Models.Pvf.Enums.PvfContainerFormat",true)!,"NewNkpi"));
        Set(group,"PvfPackFilePath",path); Set(group,"Guid",Get(Get(archive,"Header")!,"Guid")); Set(group,"FileList",fileList); Set(group,"PvfIsOpen",true);
        Call(pool,Pool,"InitStringtable",Get(group,"Strtable"));
        foreach(object entry in (IEnumerable)Get(archive,"Entries")!)
        {
            string name=((string)Get(entry,"Path")!).TrimEnd('/')+"/"+Get(entry,"Name"); name=name.TrimStart('/');
            var file=Activator.CreateInstance(FileType,new object[]{name})!;
            Set(file,"ContainerFormat",Get(group,"ContainerFormat")); Set(file,"NewPvfDataType",Get(entry,"DataType")); Set(file,"NewPvfOriginalIndex",Get(entry,"OriginalIndex"));
            byte[] raw=(byte[])Call(archive,Archive,"GetFileRawData",entry)!;
            byte[] legacy=(byte[])Call(null,Codec,"DecodeToLegacyScript",raw,pool)!;
            Call(file,FileType,"InitPlainFile",legacy,legacy.Length,false); Set(file,"NewPvfRawData",raw); Set(file,"IsNewFile",false); fileList.Add(name,file);
        }
        return group;
    }
    static void Save(object group,string output)
    {
        var task=(Task)Call(group,Group,"SavePvfPack",output,false,null,true)!; task.GetAwaiter().GetResult();
        object result=task.GetType().GetProperty("Result")!.GetValue(task)!;
        var msg=Get(result,"Msg")?.ToString(); if(!string.IsNullOrEmpty(msg)) throw new Exception("Save error: "+msg);
    }
    static void Add(object group,string path,int id,string label)
    {
        using var stream=new MemoryStream(Encoding.UTF8.GetBytes(Text(id,label)));
        if(!(bool)Call(group,Group,"ImportNewFile",path,stream,true,false,false)!) throw new Exception("Import failed: "+path);
    }
    static Dictionary<string,object> Inspect(string path)
    {
        using var pvf=PvfArchive.Open(path); var result=new Dictionary<string,object>();
        foreach(var file in pvf.Files)
        {
            var tokens=pvf.ReadTokens(file.Path);
            if(file.Path.EndsWith(".lst"))
            {
                result.Add(file.Path,new {ids=tokens.Where(t=>t.Type==0).Select(t=>t.Value).ToArray(),paths=tokens.Where(t=>t.Type==6).Select(t=>pvf.ResolveString(t.Value)).ToArray()});
                continue;
            }
            string text=pvf.ReadText(file.Path);
            int id=-1; string label="";
            for(int i=0;i+1<tokens.Length;i++) if(tokens[i].Type==3)
            {
                string tag=pvf.ResolveString(tokens[i].Value);
                if(tag=="[effect number]") id=tokens[i+1].Value;
                if(tag=="[name]") label=pvf.ResolveString(tokens[i+1].Value);
            }
            result.Add(file.Path,new {id,label,text,numbers=tokens.Where(t=>t.Type==0).Select(t=>t.Value).ToArray()});
        }
        return result;
    }
    static void AssertResults(Dictionary<string,object> results,string output)
    {
        var failures=new List<object>(); int checks=0;
        foreach(var save in results)
        foreach(var item in (Dictionary<string,object>)save.Value)
        {
            var data=JsonSerializer.SerializeToElement(item.Value);
            if(item.Key.EndsWith(".lst"))
            {
                int[] ids=data.GetProperty("ids").EnumerateArray().Select(v=>v.GetInt32()).ToArray();
                string[] paths=data.GetProperty("paths").EnumerateArray().Select(v=>v.GetString()!).ToArray();
                checks++;
                if(!ids.SequenceEqual(Enumerable.Range(1,ids.Length)) || !paths.SequenceEqual(ids.Select(id=>id<=3?$"base{id}.obj":$"added{id}.obj"))) failures.Add(new {save=save.Key,path=item.Key,reason="list mapping changed",actual=data});
                continue;
            }
            string leaf=Path.GetFileNameWithoutExtension(item.Key);
            int expectedId=int.Parse(new string(leaf.Where(char.IsDigit).ToArray()));
            string expectedLabel=(leaf.StartsWith("base")?"原始特效":"新增特效")+expectedId;
            if(save.Key.StartsWith("edited") && item.Key==$"passiveobject/95jp-test/base{expectedId}.obj")
            {
                expectedId=save.Key=="edited2" && expectedId==2?202:expectedId+100;
                expectedLabel="编辑特效"+expectedId;
            }
            checks++;
            if(data.GetProperty("id").GetInt32()!=expectedId || data.GetProperty("label").GetString()!=expectedLabel || !data.GetProperty("text").GetString()!.Contains($"fx{expectedId}.ani") || !data.GetProperty("numbers").EnumerateArray().Select(v=>v.GetInt32()).SequenceEqual(new[]{expectedId,expectedId+100,1,2,3,1,2,3}))
                failures.Add(new {save=save.Key,path=item.Key,expectedId,expectedLabel,actual=data});
        }
        File.WriteAllText(Path.Combine(output,"receipt.json"),JsonSerializer.Serialize(new {passed=failures.Count==0,checks,failures},new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine($"Regression: {checks} checks, {failures.Count} failures");
        if(failures.Count!=0) Environment.ExitCode=1;
    }
    static void UpdateList(object group,int count)
    {
        string path="passiveobject/95jp-test/effects.lst";
        string text="#PVF_File\n"+string.Join("\n",Enumerable.Range(1,count).Select(id=>$"{id}\t`"+(id<=3?$"base{id}.obj":$"added{id}.obj")+"`"));
        using var stream=new MemoryStream(Encoding.UTF8.GetBytes(text));
        var list=(IDictionary)Get(group,"FileList")!;
        bool ok=list.Contains(path)?(bool)Group.GetMethods(All).Single(m=>m.Name=="SaveFileText"&&m.GetParameters()[0].ParameterType==typeof(string)).Invoke(group,new object?[]{path,text,null})!:(bool)Call(group,Group,"ImportNewFile",path,stream,true,false,false)!;
        if(!ok) throw new Exception("List update failed");
    }
    static void Edit(object group,int originalId,int newId)
    {
        string path=$"passiveobject/95jp-test/base{originalId}.obj";
        bool ok=(bool)Group.GetMethods(All).Single(m=>m.Name=="SaveFileText"&&m.GetParameters()[0].ParameterType==typeof(string)).Invoke(group,new object?[]{path,Text(newId,"编辑特效"+newId),null})!;
        if(!ok) throw new Exception("Edit failed: "+path);
    }
    [STAThread]
    public static void Main(string[] args)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string directory=Path.GetFullPath(args[0]); string output=Path.GetFullPath(args[1]); Directory.CreateDirectory(output);
        AssemblyLoadContext.Default.Resolving+=(_,name)=>File.Exists(Path.Combine(directory,name.Name+".dll"))?AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(directory,name.Name+".dll")):null;
        Models=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(directory,"PvfCode.Models.dll"));
        Services=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(directory,"PvfCode.Services.dll"));
        var serviceAssembly=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(directory,"ServiceLocator.dll"));
        var loggerType=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(directory,"PvfCode.LoggerBase.dll")).GetType("PvfCode.LoggerBase.Ilogger",true)!;
        object proxy=DispatchProxy.Create(loggerType,typeof(QuietLogger));
        var containerType=serviceAssembly.GetType("ServiceLocator.ServiceContainer",true)!;
        containerType.GetMethod("AddService")!.MakeGenericMethod(loggerType).Invoke(containerType.GetField("Instance")!.GetValue(null),new[]{proxy});
        Archive=Services.GetType("PvfCode.Services.PvfNkpi.NewNkpiArchive",true)!; Pool=Services.GetType("PvfCode.Services.PvfNkpi.NewNkpiStringPool",true)!; Build=Services.GetType("PvfCode.Services.PvfNkpi.NewNkpiBuildFile",true)!;
        Codec=Services.GetType("PvfCode.Services.PvfNkpi.NewNkpiScriptCodec",true)!; FileType=Models.GetType("PvfCode.PvfFile",true)!; Group=Services.GetType("PvfCode.PvfGroup",true)!;
        var settingType=Models.GetType("PvfCode.AppSetting",true)!; object settings=settingType.GetProperty("Instance")!.GetValue(null)!;
        Set(Get(settings,"TreeSetting")!,"EnableNameIndexOnOpen",false);
        object pool=NewPool(); var builds=(IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(Build))!;
        for(int id=1;id<=3;id++) builds.Add(NewBuild($"passiveobject/95jp-test/base{id}.obj",(byte[])Call(null,Codec,"CompileToNewScript",Text(id,$"原始特效{id}"),pool)!));
        string first=Path.Combine(output,"base.pvf"); Call(null,Archive,"Save",first,builds,pool,new byte[20],null);
        object group=OpenGroup(first);
        for(int id=4;id<=6;id++) Add(group,$"passiveobject/95jp-test/added{id}.obj",id,$"新增特效{id}");
        UpdateList(group,6);
        string save1=Path.Combine(output,"save1.pvf"); Save(group,save1);
        var results=new Dictionary<string,object>{{"save1",Inspect(save1)}};
        // 首次保存后调用编辑器实际的剪贴板复制实现。
        foreach(int id in new[]{1,2,3}) Call(group,Group,"MoveFile",$"passiveobject/95jp-test/base{id}.obj",$"passiveobject/95jp-test/copy{id}/",false);
        for(int id=7;id<=9;id++) Add(group,$"passiveobject/95jp-test/added{id}.obj",id,$"新增特效{id}");
        UpdateList(group,9);
        string save2=Path.Combine(output,"save2.pvf"); Save(group,save2); results.Add("save2",Inspect(save2));
        string save3=Path.Combine(output,"save3.pvf"); Save(group,save3); results.Add("save3",Inspect(save3));
        group=OpenGroup(save3);
        foreach(int id in new[]{1,2,3}) Call(group,Group,"MoveFile",$"passiveobject/95jp-test/base{id}.obj",$"passiveobject/95jp-test/reopened{id}/",false);
        string save4=Path.Combine(output,"save4.pvf"); Save(group,save4); results.Add("save4",Inspect(save4));
        foreach(int id in new[]{1,2,3}) Edit(group,id,id+100);
        string edited1=Path.Combine(output,"edited1.pvf"); Save(group,edited1); results.Add("edited1",Inspect(edited1));
        Edit(group,2,202);
        string edited2=Path.Combine(output,"edited2.pvf"); Save(group,edited2); results.Add("edited2",Inspect(edited2));
        File.WriteAllText(Path.Combine(output,"results.json"),JsonSerializer.Serialize(results,new JsonSerializerOptions{WriteIndented=true}));
        AssertResults(results,output);
    }
}
