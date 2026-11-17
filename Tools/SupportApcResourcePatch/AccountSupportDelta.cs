using System.Text.Json;
using PvfLib;
using static TemplateDelta;

// 小号只复用现成职业思考与KEY，不继承固定支援的装备、额外属性、技能等级或专属倍率。
internal static class AccountSupportDelta
{
    internal static readonly int[][] Automatic =
    [
        [19,20,21,22,23,24,26,45,51,52,55,175,176,180,239,240,258],
        [30,36,40,42,79,175,176,180],
        [3,6,14,21,23,24,28,30,32,36,91,175,176,180],
        [2,19,37,175,176,180,330,332,335,337,339,341,345,367],
        [30,36,40,42,79,175,176,180,241]
    ];
    internal static void Write(PvfArchive source,string output)
    {
        if(Directory.Exists(output) || File.Exists(output))throw new IOException("Output exists");
        var definitions=Definitions.Concat([new TemplateDefinition(36900,"账号男气功","aicharacter/support/nenemperor/nenemperor.aic",
            "aicharacter/support/nenemperor/nenemperor.aic","atfighter",1,[],[])]).ToArray();
        var registry=Read(source,"aicharacter/aicharacter.lst");
        if(registry.Count%2!=0)throw new InvalidDataException("Malformed AIC registry");
        var entries=new Dictionary<string,object>(StringComparer.Ordinal);
        var manifest=new List<ScriptToken>();var report=new List<object>();
        for(int ordinal=0;ordinal<definitions.Length;ordinal++)
        {
            var definition=definitions[ordinal];int id=36950+ordinal;
            if(registry.Where((_,i)=>i%2==0).Any(token=>token.Value==id))throw new InvalidDataException("Account AIC identity occupied");
            string directory=$"aicharacter/support/account/{definition.Job}/";
            string original=definition.Id==20900?definition.Source:definition.Target;
            var actor=Read(source,original);
            var minimum=Section(source,actor,"minimum info");
            if(minimum.Count<6 || minimum[2].Value!=definition.Grow)throw new InvalidDataException("Source AI growth mismatch");
            minimum[0]=ScriptToken.String("账号支援");Replace(source,actor,"minimum info",minimum);
            foreach(string tag in new[]{"skill","quick skill","quick item","equipment","custom skill level","skill correction"})Replace(source,actor,tag,[]);
            foreach(string tag in new[]{"skill data up","team status rate","avatar color","key cooltime","no cooltime","superarmor for down","USE FSM AI","speech on situation"})Drop(source,actor,tag);
            Replace(source,actor,"additional character status",Section(source,actor,"additional character status").Select(token=>
                token.Kind==2?ScriptToken.Float(0):token.Kind==0?ScriptToken.Int(0):throw new InvalidDataException("Unknown additional status")));
            Replace(source,actor,"character status rate",Section(source,actor,"character status rate").Select(token=>
                token.Kind==2?ScriptToken.Float(1):token.Kind==0?ScriptToken.Int(1):throw new InvalidDataException("Unknown status rate")));
            Set(source,actor,"attack damage rate",ScriptToken.Float(1));
            var originalKeys=SupportOpeningDelta.Ordinals(source,original);
            // 中性KEY流会重新排列，原模板中的普攻空位不能沿用为技能序号。
            var keys=originalKeys.Keys.Select((skill,ordinal)=>(skill,ordinal)).ToDictionary(pair=>pair.skill,pair=>pair.ordinal);
            var index=SkillIndex(source,definition.Job);
            // 按五个已接通转职的LST定点读取；不遍历归档、地图、装备或其他职业。
            foreach(var pair in index)
            {
                if(pair.Key>=512 || keys.ContainsKey(pair.Key))continue;
                var skill=Read(source,pair.Value);
                var fitness=Section(source,skill,"skill fitness growtype");
                if(Section(source,skill,"type") is not [{Text:"[active]"}] ||
                    !fitness.Any(t=>t.Kind==0 && t.Value==definition.Grow) ||
                    Section(source,skill,"feature skill type").Count!=0 || Section(source,skill,"combo set").Count!=0 ||
                    Section(source,skill,"required level").FirstOrDefault()?.Value>95)continue;
                keys.Add(pair.Key,keys.Count);
            }
            if(keys.Count is <1 or >128)throw new InvalidDataException("Account AI key count exceeds capacity");
            Replace(source,actor,"key stream",keys.Keys.SelectMany(skill=>new[]{ScriptToken.String(""),ScriptToken.String($"support_{skill}.key")})
                .Concat([ScriptToken.String(""),ScriptToken.String("support_attack.key")]));
            Replace(source,actor,"ai pattern",new[]{"Event.ai","DestinationSelect.ai","Action.ai","MoveMethod.ai"}.Select(ScriptToken.String));
            Add(directory+"account.aic",actor);
            registry.AddRange([ScriptToken.Int(id),ScriptToken.String((directory+"account.aic")["aicharacter/".Length..])]);
            var sourceDirectory=original[..(original.LastIndexOf('/')+1)];
            foreach(int skill in keys.Keys)
            {
                string leaf=$"key/support_{skill}.key";
                Add(directory+leaf,source.Contains(sourceDirectory+leaf)?Read(source,sourceDirectory+leaf):
                    [ScriptToken.Tag("[input]"),ScriptToken.String("target current direction"),ScriptToken.Int(30),ScriptToken.String("time"),ScriptToken.Int(30),
                     ScriptToken.Tag("[input]"),ScriptToken.String($"skill:{skill}"),ScriptToken.Int(30),ScriptToken.String("time"),ScriptToken.Int(100)]);
            }
            Add(directory+"key/support_attack.key",AiPrograms.BasicAttack());
            var automatic=Automatic[ordinal].Where(keys.ContainsKey).ToHashSet();
            foreach(var pair in AiPrograms.Action(definition,includeBasicAttack:true,skillOrdinals:keys,accountBuffs:automatic))Add(directory+"ai/"+pair.Key,pair.Value);
            Add(directory+"ai/event.ai",Read(source,sourceDirectory+"ai/event.ai"));
            foreach(string leaf in new[]{"destinationselect.ai","movemethod.ai"})Add(directory+"ai/"+leaf,AiPrograms.Escort(source,sourceDirectory+"ai/"+leaf,definition));
            manifest.AddRange([ScriptToken.Tag("[profile]"),ScriptToken.Int(definition.Id),ScriptToken.Int(id),
                ..automatic.Order().Select(ScriptToken.Int),ScriptToken.Tag("[/profile]")]);
            report.Add(new{baseId=definition.Id,templateId=id,path=directory+"account.aic",keys=keys.Keys.ToArray(),automatic=automatic.Order().ToArray()});
        }
        Add("aicharacter/aicharacter.lst",registry);Add("etc/account_support_profiles.etc",manifest);
        Directory.CreateDirectory(output);
        var options=new JsonSerializerOptions{WriteIndented=true};
        File.WriteAllText(Path.Combine(output,"delta.json"),JsonSerializer.Serialize(new{schema="support-profile-delta-v1",entries=entries.Values},options));
        File.WriteAllText(Path.Combine(output,"account-support-report.json"),JsonSerializer.Serialize(new{templates=report,resources=entries.Count,
            wholePvfHashComputed=false,mapScan=false,fixedSupportsChanged=false,gameplay="pending"},options));
        Console.WriteLine($"ACCOUNT_SUPPORT_DELTA templates=5 resources={entries.Count}; fixed AIC/MAP/EQU/SKL unchanged");

        void Add(string path,List<ScriptToken> tokens)
        {
            if(!entries.TryAdd(path,new{path,data_type=1,append=!source.Contains(path),
                expected_before_sha256=source.Contains(path)?MapMigration.Hash(source.ReadRaw(path)):null,tokens}))throw new InvalidDataException("Duplicate resource");
        }
    }
}
