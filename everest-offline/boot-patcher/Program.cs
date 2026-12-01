using Mono.Cecil;
using Mono.Cecil.Cil;
using System.Security.Cryptography;
using System.Text;

const string GameHash = "F083E95631C02B479FCA8E5F0216DA8CF1F293CC280874A0D7F803332B0BB23C";
const string FnaHash = "4CF5944083C1E51E7F0F32EE7631F5B5681011F45007B295E0A70FB6BBE0FBBB";
const string HookHash = "94D484AB5A24069DF00BB4B6F63C4BBA9855F4E49631CC3FD0DB1CAEB538D43C";
static string Hash(string path) { using var f=File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(f)); }
static void Require(bool ok,string message) { if(!ok) throw new InvalidDataException(message); }
static MethodDefinition Method(TypeDefinition type,string name,int args) =>
    type.Methods.Single(m=>m.Name==name && m.Parameters.Count==args);
static bool Call(Instruction i,string type,string name) =>
    i.Operand is MethodReference m && m.DeclaringType.FullName==type && m.Name==name;
static void Reset(MethodDefinition m) {
    Require(m.HasBody && m.IsStatic,"Unexpected method shape: "+m.FullName);
    m.Body.Instructions.Clear(); m.Body.ExceptionHandlers.Clear(); m.Body.Variables.Clear();
}
static void ReplaceWithThrow(MethodDefinition m,ModuleDefinition mod,string msg) {
    Reset(m);
    var il=m.Body.GetILProcessor();
    il.Emit(OpCodes.Ldstr,msg);
    il.Emit(OpCodes.Newobj,mod.ImportReference(typeof(NotSupportedException).GetConstructor(new[]{typeof(string)})!));
    il.Emit(OpCodes.Throw);
}
static void InsertAfter(ILProcessor il,Instruction anchor,params Instruction[] items) {
    foreach(var i in items) { il.InsertAfter(anchor,i); anchor=i; }
}
static void ReplaceExit(MethodDefinition m,bool rethrow) {
    var call=m.Body.Instructions.Where(i=>Call(i,"System.Environment","Exit")).Single();
    call.OpCode=OpCodes.Pop; call.Operand=null;
    if(rethrow) InsertAfter(m.Body.GetILProcessor(),call,Instruction.Create(OpCodes.Ldarg_0),Instruction.Create(OpCodes.Throw));
}
static void ExpandBranches(MethodDefinition m) {
    foreach(var i in m.Body.Instructions) i.OpCode=i.OpCode.Code switch {
        Code.Br_S=>OpCodes.Br, Code.Brfalse_S=>OpCodes.Brfalse, Code.Brtrue_S=>OpCodes.Brtrue,
        Code.Beq_S=>OpCodes.Beq, Code.Bge_S=>OpCodes.Bge, Code.Bge_Un_S=>OpCodes.Bge_Un,
        Code.Bgt_S=>OpCodes.Bgt, Code.Bgt_Un_S=>OpCodes.Bgt_Un, Code.Ble_S=>OpCodes.Ble,
        Code.Ble_Un_S=>OpCodes.Ble_Un, Code.Blt_S=>OpCodes.Blt, Code.Blt_Un_S=>OpCodes.Blt_Un,
        Code.Bne_Un_S=>OpCodes.Bne_Un, Code.Leave_S=>OpCodes.Leave, _=>i.OpCode
    };
}
static void DropSteamLauncherBranch(MethodDefinition m,string name,int args,bool takeOfflineContinuation) {
    var call=m.Body.Instructions.Single(i=>Call(i,"Steamworks.SteamAPI",name));
    var target=(MethodReference)call.Operand;
    Require(!target.HasThis && target.Parameters.Count==args && target.ReturnType.FullName=="System.Boolean",
        "Unexpected Steam startup call: "+target.FullName);
    var branch=call.Next;
    while(branch!=null && branch.OpCode==OpCodes.Nop) branch=branch.Next;
    Require(branch!=null && branch.Operand is Instruction &&
        (branch.OpCode.Code is Code.Brtrue or Code.Brtrue_S or Code.Brfalse or Code.Brfalse_S),
        "Unrecognized conditional Steam startup block: "+name);
    // Remove the unsupported desktop initialization/check altogether. Choose
    // the standalone continuation, not a fake implementation of SteamAPI.
    bool whenTrue=branch!.OpCode.Code is Code.Brtrue or Code.Brtrue_S;
    call.OpCode=args==1?OpCodes.Pop:OpCodes.Nop; call.Operand=null;
    if(whenTrue==takeOfflineContinuation) branch.OpCode=OpCodes.Br;
    else { branch.OpCode=OpCodes.Nop; branch.Operand=null; }
}
static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> roots) {
    foreach(var t in roots) {
        yield return t;
        foreach(var child in AllTypes(t.NestedTypes)) yield return child;
    }
}
static IEnumerable<MethodDefinition> AllMethods(ModuleDefinition mod) =>
    AllTypes(mod.Types).SelectMany(t=>t.Methods).Where(m=>m.HasBody);
static bool IsGcSetter(Instruction i) => Call(i,"System.Runtime.GCSettings","set_LatencyMode");
static int PatchGcLatency(ModuleDefinition mod) {
    int count=0;
    foreach(var m in AllMethods(mod)) {
        foreach(var i in m.Body.Instructions.Where(IsGcSetter)) {
            var mr=(MethodReference)i.Operand!;
            Require(i.OpCode==OpCodes.Call && !mr.HasThis && mr.Parameters.Count==1 &&
                mr.Parameters[0].ParameterType.FullName=="System.Runtime.GCLatencyMode" &&
                mr.ReturnType.FullName=="System.Void","Unexpected GC setter call: "+m.FullName);
            i.OpCode=OpCodes.Pop;i.Operand=null;count++;
            Console.WriteLine("GC default retained: "+m.FullName);
        }
    }
    Require(!AllMethods(mod).Any(m=>m.Body.Instructions.Any(IsGcSetter)),"GC setter remains");
    return count;
}
static void DisableOptional(ModuleDefinition mod,string type,string name,string reason) {
    var m=Method(mod.GetType(type),name,0);
    Require(m.ReturnType.FullName=="System.Void","Unexpected optional method: "+m.FullName);
    Reset(m);
    var il=m.Body.GetILProcessor();
    il.Emit(OpCodes.Ldstr,"[tvOS boot-only] Disabled "+type+"."+name+": "+reason);
    il.Emit(OpCodes.Call,mod.ImportReference(typeof(Console).GetMethod("WriteLine",new[]{typeof(string)})!));
    il.Emit(OpCodes.Ret);
}
static string? Risk(MethodReference r) {
    string t=r.DeclaringType.FullName,n=r.Name;
    if(t=="System.Runtime.GCSettings" && n=="set_LatencyMode") return "CONFIRMED GC setter";
    if(t=="System.GC" && (n.Contains("NoGCRegion")||n.Contains("FullGC"))) return "GC control";
    if(t.StartsWith("System.Diagnostics.Process",StringComparison.Ordinal)) return "desktop process";
    if(t=="System.Environment" && n is "Exit" or "FailFast") return "process termination";
    if(t=="System.Threading.Thread" && n is "SetApartmentState" or "TrySetApartmentState" or "Abort" or "Suspend" or "Resume") return "thread platform";
    if(t.StartsWith("System.IO.MemoryMappedFiles.",StringComparison.Ordinal)) return "memory mapping";
    if(t.StartsWith("System.Reflection.Emit.",StringComparison.Ordinal)) return "dynamic IL (not automatically unsupported)";
    if(t.StartsWith("MonoMod.RuntimeDetour.",StringComparison.Ordinal) && n is ".ctor" or "Apply" or "Add" or "Modify") return "runtime hooks";
    if(t=="System.Reflection.Assembly" && n=="GetEntryAssembly") return "host entry assembly mismatch";
    if(t=="System.Reflection.Assembly" && n is "LoadFrom" or "LoadFile" or "Load") return "assembly loading";
    if(t=="System.Runtime.InteropServices.NativeLibrary" && n is "Load" or "TryLoad") return "native library loading";
    if(t.StartsWith("Steamworks.",StringComparison.Ordinal) && n!=".ctor") return "Steam service";
    if(t.StartsWith("Discord.",StringComparison.Ordinal)) return "Discord SDK";
    if(t.StartsWith("NLua.",StringComparison.Ordinal)||t.StartsWith("KeraLua.",StringComparison.Ordinal)) return "Lua";
    if(t.StartsWith("System.IO.",StringComparison.Ordinal) && (n.StartsWith("Write",StringComparison.Ordinal)||n.StartsWith("Create",StringComparison.Ordinal)||n is "Move" or "Delete" or "OpenWrite")) return "writable path review";
    if(t.StartsWith("Microsoft.Win32.Registry",StringComparison.Ordinal)) return "desktop registry";
    if(t=="System.Console" && n is "ReadKey" or "SetWindowSize" or "SetBufferSize") return "desktop console";
    return null;
}
static void Audit(ModuleDefinition mod,List<string> report,Dictionary<string,int> counts) {
    foreach(var m in AllMethods(mod)) {
        foreach(var i in m.Body.Instructions) {
            if(i.Operand is not MethodReference r) continue;
            var risk=Risk(r);
            if(risk==null) continue;
            counts[risk]=counts.GetValueOrDefault(risk)+1;
            report.Add($"{risk} | {mod.Assembly.Name.Name} | {m.FullName} | IL_{i.Offset:X4} | {r.FullName}");
        }
    }
    foreach(var m in AllTypes(mod.Types).SelectMany(t=>t.Methods).Where(m=>m.HasPInvokeInfo)) {
        counts["P/Invoke declaration"]=counts.GetValueOrDefault("P/Invoke declaration")+1;
        report.Add($"P/Invoke declaration | {mod.Assembly.Name.Name} | {m.FullName} | {m.PInvokeInfo.Module.Name}!{m.PInvokeInfo.EntryPoint}");
    }
}
static void SkipCoreOptionalHooks(ModuleDefinition mod) {
    // Match the three constructor signatures observed in the user's v3 audit.
    // Preserve argument evaluation, branch targets, field stores and all other
    // CoreModule.Load behavior. Consume exactly the two constructor arguments
    // and supply null (the optional hook fields' uninitialized state).
    var m=Method(mod.GetType("Celeste.Mod.Core.CoreModule"),"Load",0);
    Require(m.HasBody && !m.IsStatic && m.ReturnType.FullName=="System.Void","Unexpected CoreModule.Load");
    var hooks=m.Body.Instructions.Where(i=>i.OpCode==OpCodes.Newobj && i.Operand is MethodReference r &&
        r.DeclaringType.FullName is "MonoMod.RuntimeDetour.Hook" or "MonoMod.RuntimeDetour.ILHook").ToArray();
    var signatures=hooks.Select(i=>((MethodReference)i.Operand!).FullName).ToArray();
    const string ilHook="System.Void MonoMod.RuntimeDetour.ILHook::.ctor(System.Reflection.MethodBase,MonoMod.Cil.ILContext/Manipulator)";
    const string hook="System.Void MonoMod.RuntimeDetour.Hook::.ctor(System.Reflection.MethodBase,System.Delegate)";
    Require(hooks.Length==3 && signatures.Count(x=>x==ilHook)==1 && signatures.Count(x=>x==hook)==2,
        "Unexpected CoreModule hook constructors: "+string.Join("; ",signatures));
    var il=m.Body.GetILProcessor();
    foreach(var i in hooks) {
        var ctor=(MethodReference)i.Operand!;
        Require(ctor.HasThis && ctor.Parameters.Count==2 && !ctor.DeclaringType.IsValueType,
            "Unexpected hook constructor stack shape: "+ctor.FullName);
        i.OpCode=OpCodes.Pop; i.Operand=null;
        InsertAfter(il,i,Instruction.Create(OpCodes.Pop),Instruction.Create(OpCodes.Ldnull));
        Console.WriteLine("Boot-only: suppressed "+ctor.FullName);
    }
    ExpandBranches(m);
    Require(!m.Body.Instructions.Any(i=>i.OpCode==OpCodes.Newobj && i.Operand is MethodReference r &&
        r.DeclaringType.FullName is "MonoMod.RuntimeDetour.Hook" or "MonoMod.RuntimeDetour.ILHook"),"Core startup hook remains");
    Console.WriteLine("Boot-only: three optional CoreModule hooks suppressed; core events retained.");
}
static void TestCoreOptionalHooks() {
    using var fixture=AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("HookPatchFixture",new Version(1,0)),"HookPatchFixture",ModuleKind.Dll);
    var mod=fixture.MainModule;
    var methodBase=mod.ImportReference(typeof(System.Reflection.MethodBase));
    var del=mod.ImportReference(typeof(Delegate));
    var objCtor=mod.ImportReference(typeof(object).GetConstructor(Type.EmptyTypes)!);
    var errorCtor=mod.ImportReference(typeof(InvalidOperationException).GetConstructor(new[]{typeof(string)})!);
    var context=new TypeDefinition("MonoMod.Cil","ILContext",Mono.Cecil.TypeAttributes.Public,mod.TypeSystem.Object);
    mod.Types.Add(context);
    var manipulator=new TypeDefinition("","Manipulator",Mono.Cecil.TypeAttributes.NestedPublic,mod.TypeSystem.Object);
    context.NestedTypes.Add(manipulator);
    MethodDefinition FakeHook(string name,TypeReference argument) {
        var t=new TypeDefinition("MonoMod.RuntimeDetour",name,Mono.Cecil.TypeAttributes.Public,mod.TypeSystem.Object);
        mod.Types.Add(t);
        var ctor=new MethodDefinition(".ctor",Mono.Cecil.MethodAttributes.Public|Mono.Cecil.MethodAttributes.SpecialName|Mono.Cecil.MethodAttributes.RTSpecialName,mod.TypeSystem.Void);
        t.Methods.Add(ctor);
        ctor.Parameters.Add(new ParameterDefinition(methodBase));
        ctor.Parameters.Add(new ParameterDefinition(argument));
        var il=ctor.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Call,objCtor);
        il.Emit(OpCodes.Ldstr,"Optional hook constructor should not execute");il.Emit(OpCodes.Newobj,errorCtor);il.Emit(OpCodes.Throw);
        return ctor;
    }
    var hook=FakeHook("Hook",del);
    var ilHook=FakeHook("ILHook",manipulator);
    var core=new TypeDefinition("Celeste.Mod.Core","CoreModule",Mono.Cecil.TypeAttributes.Public,mod.TypeSystem.Object);
    mod.Types.Add(core);
    var c=new MethodDefinition(".ctor",Mono.Cecil.MethodAttributes.Public|Mono.Cecil.MethodAttributes.SpecialName|Mono.Cecil.MethodAttributes.RTSpecialName,mod.TypeSystem.Void);
    core.Methods.Add(c);
    var cil=c.Body.GetILProcessor();cil.Emit(OpCodes.Ldarg_0);cil.Emit(OpCodes.Call,objCtor);cil.Emit(OpCodes.Ret);
    var marker=new FieldDefinition("Marker",Mono.Cecil.FieldAttributes.Public,mod.TypeSystem.Int32);
    core.Fields.Add(marker);
    var m=new MethodDefinition("Load",Mono.Cecil.MethodAttributes.Public,mod.TypeSystem.Void);
    core.Methods.Add(m);
    var mil=m.Body.GetILProcessor();
    mil.Emit(OpCodes.Ldarg_0);mil.Emit(OpCodes.Ldc_I4_1);mil.Emit(OpCodes.Stfld,marker);
    int index=0;
    foreach(var ctor in new[]{ilHook,hook,hook}) {
        var field=new FieldDefinition("DeliberatelyDifferentField"+index++,Mono.Cecil.FieldAttributes.Public,ctor.DeclaringType);
        core.Fields.Add(field);
        mil.Emit(OpCodes.Ldarg_0);mil.Emit(OpCodes.Ldnull);mil.Emit(OpCodes.Ldnull);
        mil.Emit(OpCodes.Newobj,ctor);mil.Emit(OpCodes.Stfld,field);
    }
    mil.Emit(OpCodes.Ldarg_0);mil.Emit(OpCodes.Ldc_I4,42);mil.Emit(OpCodes.Stfld,marker);mil.Emit(OpCodes.Ret);
    SkipCoreOptionalHooks(mod);
    using var stream=new MemoryStream();fixture.Write(stream);
    var loaded=System.Reflection.Assembly.Load(stream.ToArray());
    var type=loaded.GetType("Celeste.Mod.Core.CoreModule",throwOnError:true)!;
    var instance=Activator.CreateInstance(type)!;
    type.GetMethod("Load")!.Invoke(instance,null);
    Require((int)type.GetField("Marker")!.GetValue(instance)! == 42,"Non-hook code did not execute");
    foreach(var field in type.GetFields().Where(f=>f.Name.StartsWith("DeliberatelyDifferentField",StringComparison.Ordinal)))
        Require(field.GetValue(instance)==null,"Optional hook field must remain null");
    Console.WriteLine("PASS: actual constructor signatures, renamed fields, stack behavior and ordinary code execution");
}
static void SelfTest() {
    using var fixture=AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("Fixture",new Version(1,0)),"Fixture",ModuleKind.Dll);
    var mod=fixture.MainModule;
    var setter=mod.ImportReference(typeof(System.Runtime.GCSettings).GetProperty("LatencyMode")!.SetMethod!);
    foreach(var name in new[]{"Celeste","Engine"}) {
        var type=new TypeDefinition("Fixture",name,Mono.Cecil.TypeAttributes.Public,mod.TypeSystem.Object);
        mod.Types.Add(type);
        var nested=new TypeDefinition("","Nested",Mono.Cecil.TypeAttributes.NestedPrivate,mod.TypeSystem.Object);
        type.NestedTypes.Add(nested);
        foreach(var t in new[]{type,nested}) {
            var m=new MethodDefinition("Test",Mono.Cecil.MethodAttributes.Public|Mono.Cecil.MethodAttributes.Static,mod.TypeSystem.Void);
            t.Methods.Add(m);
            var il=m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldc_I4_1);il.Emit(OpCodes.Call,setter);il.Emit(OpCodes.Ret);
        }
    }
    Require(PatchGcLatency(mod)==4,"Expected GC setters in all top-level and nested types");
    Require(PatchGcLatency(mod)==0,"Unexpected repeated GC change");
    using var stream=new MemoryStream();fixture.Write(stream);stream.Position=0;
    using var reread=AssemblyDefinition.ReadAssembly(stream);
    Require(!AllMethods(reread.MainModule).Any(m=>m.Body.Instructions.Any(IsGcSetter)),"Written fixture still has setter");
    Require(AllMethods(reread.MainModule).Count(m=>m.Body.Instructions.Any(i=>i.OpCode==OpCodes.Pop))==4,"Stack consumption missing");
    Console.WriteLine("PASS: recursive GC rewrite, repeat safety and serialized metadata verification");
}
static void PatchOfflineServices(ModuleDefinition mod) {
    var celeste=mod.GetType("Celeste.Celeste");
    var main=Method(celeste,"orig_Main",1);
    DropSteamLauncherBranch(main,"RestartAppIfNecessary",1,false);
    DropSteamLauncherBranch(main,"Init",0,true);
    var language=main.Body.Instructions.Single(i=>Call(i,"Steamworks.SteamApps","GetCurrentGameLanguage"));
    var languageMethod=(MethodReference)language.Operand;
    Require(!languageMethod.HasThis && languageMethod.Parameters.Count==0 &&
        languageMethod.ReturnType.FullName=="System.String","Unexpected Steam language method");
    language.OpCode=OpCodes.Ldstr; language.Operand="english";
    int callbacks=0, stats=0;
    foreach(var m in celeste.Methods.Where(m=>m.HasBody)) {
        foreach(var i in m.Body.Instructions) {
            if(i.Operand is not MethodReference mr) continue;
            if(mr.DeclaringType.FullName=="Steamworks.SteamAPI" && mr.Name is "RunCallbacks" or "Shutdown") {
                Require(!mr.HasThis && mr.Parameters.Count==0 && mr.ReturnType.FullName=="System.Void","Unexpected Steam service call");
                i.OpCode=OpCodes.Nop;i.Operand=null;callbacks++;
            }
        }
        ExpandBranches(m);
    }
    // Disable only the known optional achievements/statistics endpoints. Out
    // parameters are initialized, reads return unavailable, writes do nothing.
    var holder=new TypeDefinition("Celeste","TvosOfflineServices",
        Mono.Cecil.TypeAttributes.NotPublic|Mono.Cecil.TypeAttributes.Abstract|Mono.Cecil.TypeAttributes.Sealed,
        mod.TypeSystem.Object);
    mod.Types.Add(holder);
    var allowed=new HashSet<string>{"GetAchievement","SetAchievement","RequestCurrentStats","RequestGlobalStats",
        "GetStat","SetStat","GetGlobalStat","StoreStats"};
    var stubs=new Dictionary<string,MethodDefinition>(StringComparer.Ordinal);
    foreach(var name in new[]{"Celeste.Achievements","Celeste.Stats"}) {
        var type=mod.GetType(name);
        foreach(var m in type.Methods.Where(m=>m.HasBody)) {
            foreach(var i in m.Body.Instructions) {
                if(i.Operand is not MethodReference mr || mr.DeclaringType.FullName!="Steamworks.SteamUserStats") continue;
                Require(allowed.Contains(mr.Name) && !mr.HasThis && !mr.HasGenericParameters,
                    "Unexpected optional stats endpoint: "+mr.FullName);
                if(!stubs.TryGetValue(mr.FullName,out var stub)) {
                    stub=new MethodDefinition("Unavailable"+stubs.Count,
                        Mono.Cecil.MethodAttributes.Assembly|Mono.Cecil.MethodAttributes.Static,
                        mod.ImportReference(mr.ReturnType));
                    foreach(var p in mr.Parameters) stub.Parameters.Add(new ParameterDefinition(mod.ImportReference(p.ParameterType)));
                    holder.Methods.Add(stub);
                    var il=stub.Body.GetILProcessor();
                    foreach(var p in stub.Parameters) if(p.ParameterType is ByReferenceType byref) {
                        il.Emit(OpCodes.Ldarg,p);il.Emit(OpCodes.Initobj,mod.ImportReference(byref.ElementType));
                    }
                    if(stub.ReturnType.FullName!="System.Void") {
                        Require(stub.ReturnType.FullName=="System.Boolean" || stub.ReturnType.IsValueType,
                            "Unexpected optional stats return type: "+stub.ReturnType.FullName);
                        var local=new VariableDefinition(stub.ReturnType);
                        stub.Body.Variables.Add(local);stub.Body.InitLocals=true;
                        il.Emit(OpCodes.Ldloca,local);il.Emit(OpCodes.Initobj,stub.ReturnType);il.Emit(OpCodes.Ldloc,local);
                    }
                    il.Emit(OpCodes.Ret);
                    stubs.Add(mr.FullName,stub);
                }
                i.OpCode=OpCodes.Call;i.Operand=stub;stats++;
            }
            ExpandBranches(m);
        }
    }
    // Previously confirmed physical v9 fix for interpreter access to this nested type.
    var tile=mod.GetType("Celeste.AnimatedTiles")?.NestedTypes.SingleOrDefault(t=>t.Name=="Tile");
    if(tile!=null && tile.IsNestedPrivate) {
        tile.Attributes=(tile.Attributes & ~Mono.Cecil.TypeAttributes.VisibilityMask)|Mono.Cecil.TypeAttributes.NestedPublic;
        Console.WriteLine("Applied known AnimatedTiles.Tile visibility fix.");
    }
    Console.WriteLine($"Standalone startup: removed desktop Steam launch/init/language; callbacks={callbacks}, optional stats endpoints={stats}.");
}
static void Patch(AssemblyDefinition game) {
    var mod=game.MainModule;
    var boot=mod.GetType("Celeste.Mod.BOOT");
    var main=Method(boot,"Main",1);
    Require(main==mod.EntryPoint,"Wrong original entry point");
    var setup=Method(boot,"SetupNativeLibPaths",0);
    Reset(setup); setup.Body.GetILProcessor().Emit(OpCodes.Ret);
    var launcher=Method(boot,"RestartViaLauncher",0);
    Require(launcher.ReturnType.FullName=="System.Boolean","Unexpected launcher return type");
    Reset(launcher); launcher.Body.GetILProcessor().Emit(OpCodes.Ldc_I4_0); launcher.Body.GetILProcessor().Emit(OpCodes.Ret);
    ReplaceWithThrow(Method(boot,"StartCelesteProcess",2),mod,"Desktop process restart is unavailable in the tvOS test host.");
    ReplaceWithThrow(Method(boot,"StartVanilla",0),mod,"Use the separate vanilla app on tvOS.");
    ReplaceExit(main,false);
    ReplaceExit(Method(mod.GetType("Celeste.Celeste"),"CriticalFailureHandler",1),true);
    // ErrorLog.Open already honors EVEREST_NO_ERRORLOG_ON_CRASH. Retain logging.
    var getEnv=mod.ImportReference(typeof(Environment).GetMethod("GetEnvironmentVariable",new[]{typeof(string)})!);
    var combine=mod.ImportReference(typeof(Path).GetMethod("Combine",new[]{typeof(string),typeof(string)})!);
    var everest=mod.GetType("Celeste.Mod.Everest");
    var eboot=Method(everest,"Boot",0);
    var setters=eboot.Body.Instructions.Where(i=>Call(i,"Celeste.Mod.Everest","set_PathEverest")).ToArray();
    Require(setters.Length==2,"Unexpected PathEverest anchors");
    var eil=eboot.Body.GetILProcessor();
    foreach(var setter in setters) {
        var target=(MethodReference)setter.Operand!;
        setter.OpCode=OpCodes.Pop;setter.Operand=null;
        InsertAfter(eil,setter,Instruction.Create(OpCodes.Ldstr,"EVEREST_TVOS_WORKDIR"),
            Instruction.Create(OpCodes.Call,getEnv),Instruction.Create(OpCodes.Call,target));
    }
    var user=mod.GetType("Celeste.UserIO");
    var cctor=Method(user,".cctor",0);
    var uil=cctor.Body.GetILProcessor();
    foreach(var name in new[]{"SavePath","BackupPath"}) {
        var field=user.Fields.Single(f=>f.Name==name && f.IsStatic && f.FieldType.FullName=="System.String");
        var store=cctor.Body.Instructions.Single(i=>i.OpCode==OpCodes.Stsfld && i.Operand is FieldReference fr && fr.FullName==field.FullName);
        store.OpCode=OpCodes.Pop;store.Operand=null;
        InsertAfter(uil,store,Instruction.Create(OpCodes.Ldstr,"EVEREST_SAVEPATH"),Instruction.Create(OpCodes.Call,getEnv),
            Instruction.Create(OpCodes.Ldstr,name=="SavePath"?"Saves":"Backups"),Instruction.Create(OpCodes.Call,combine),
            Instruction.Create(OpCodes.Stsfld,field));
    }
    // Cecil does not automatically expand short branch encodings after inserting IL.
    foreach(var m in new[]{main,Method(mod.GetType("Celeste.Celeste"),"CriticalFailureHandler",1),eboot,cctor}) {
        foreach(var i in m.Body.Instructions) i.OpCode=i.OpCode.Code switch {
            Code.Br_S=>OpCodes.Br, Code.Brfalse_S=>OpCodes.Brfalse, Code.Brtrue_S=>OpCodes.Brtrue,
            Code.Beq_S=>OpCodes.Beq, Code.Bge_S=>OpCodes.Bge, Code.Bge_Un_S=>OpCodes.Bge_Un,
            Code.Bgt_S=>OpCodes.Bgt, Code.Bgt_Un_S=>OpCodes.Bgt_Un, Code.Ble_S=>OpCodes.Ble,
            Code.Ble_Un_S=>OpCodes.Ble_Un, Code.Blt_S=>OpCodes.Blt, Code.Blt_Un_S=>OpCodes.Blt_Un,
            Code.Bne_Un_S=>OpCodes.Bne_Un, Code.Leave_S=>OpCodes.Leave, _=>i.OpCode
        };
    }
    PatchOfflineServices(mod);
    Require(AllMethods(mod).Any(m=>m.DeclaringType.FullName=="Monocle.Engine" && m.Body.Instructions.Any(IsGcSetter)), "Expected physical crash anchor absent");
    Require(PatchGcLatency(mod)>0,"No GC setters removed");
    DisableOptional(mod,"Celeste.Mod.Helpers.LegacyMonoMod.LegacyMonoModCompatLayer","Initialize","native detour backend not yet supported; no user mods permitted");
    DisableOptional(mod,"Celeste.Mod.Helpers.LegacyMonoMod.LegacyMonoModCompatLayer","Uninitialize","legacy compatibility layer was not initialized");
    DisableOptional(mod,"Celeste.Mod.Everest/LuaLoader","Initialize","native Lua not packaged; Lua mods unavailable");
    DisableOptional(mod,"Celeste.Mod.AutoSplitter","Init","desktop autosplitter memory mapping not required for boot");
    SkipCoreOptionalHooks(mod);
    Console.WriteLine("Applied host-native resolver, no desktop relaunch, return-to-host diagnostics, writable Everest and save roots.");
}
if(args.Length==1 && args[0]=="--self-test") { SelfTest(); TestCoreOptionalHooks(); return; }
if(args.Length!=2) throw new ArgumentException("Usage: BootPatcher <offline-stage> <new-payload-dir>");
string src=Path.GetFullPath(args[0]), dst=Path.GetFullPath(args[1]);
Require(!Directory.Exists(dst)&&!File.Exists(dst),"Choose a new output directory");
Require(!dst.StartsWith(src+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),"Output must be outside original stage");
foreach(var pair in new[]{("Celeste.dll",GameHash),("FNA.dll",FnaHash),("MMHOOK_Celeste.dll",HookHash)})
    Require(Hash(Path.Combine(src,pair.Item1))==pair.Item2,"Input hash differs: "+pair.Item1);
var runtimeDir=System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
var framework=Directory.EnumerateFiles(runtimeDir,"*.dll")
    .Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
framework.UnionWith(new[]{"mscorlib","System","System.Core","System.Xml","netstandard"});
// Compute the local non-framework closure before writing anything.
var pending=new Queue<string>(new[]{"Celeste","Celeste.Content","FNA","MMHOOK_Celeste"});
var files=new SortedDictionary<string,string>(StringComparer.OrdinalIgnoreCase);
while(pending.TryDequeue(out var name)) {
    if(files.ContainsKey(name)||framework.Contains(name)) continue;
    Require(name.Length<=95 && name.All(c=>char.IsAsciiLetterOrDigit(c)||c is '.' or '-' or '_'),"Unsafe assembly name");
    string path=Path.Combine(src,name+".dll");
    Require(File.Exists(path),"Unresolved local dependency: "+name);
    using var a=AssemblyDefinition.ReadAssembly(path);
    Require(a.Name.Name==name,"Assembly name differs: "+name);
    files.Add(name,path);
    foreach(var r in a.MainModule.AssemblyReferences) pending.Enqueue(r.Name);
}
Require(files.Count>=4 && files.Count<95,"Unexpected closure size");
using var game=AssemblyDefinition.ReadAssembly(files["Celeste"],new ReaderParameters{InMemory=true});
Patch(game);
using var fna=AssemblyDefinition.ReadAssembly(files["FNA"],new ReaderParameters{InMemory=true});
int fnaGc=PatchGcLatency(fna.MainModule);
var report=new List<string>{"Static audit of patched local payload; not reachability, ABI, or runtime proof.","Optional features disabled for empty-Mods boot only: legacy compatibility hook, Lua (including CoreModule hooks), legacy-XNA timing hook, desktop autosplitter."};
var counts=new Dictionary<string,int>();
foreach(var kv in files) {
    if(kv.Key=="Celeste") Audit(game.MainModule,report,counts);
    else if(kv.Key=="FNA") Audit(fna.MainModule,report,counts);
    else {
        using var a=AssemblyDefinition.ReadAssembly(kv.Value);
        Audit(a.MainModule,report,counts);
    }
}
foreach(var kv in counts.OrderBy(kv=>kv.Key)) Console.WriteLine($"AUDIT {kv.Key}: {kv.Value}");
Require(!counts.ContainsKey("CONFIRMED GC setter"),"An unreviewed GC latency setter remains in the payload");
 // Originals remain untouched; fail closed if any locked anchor differs.
Directory.CreateDirectory(dst);
foreach(var kv in files) {
    string path=Path.Combine(dst,kv.Key+".dll");
    if(kv.Key=="Celeste") game.Write(path); else if(kv.Key=="FNA" && fnaGc>0) fna.Write(path); else File.Copy(kv.Value,path);
}
using(var patched=AssemblyDefinition.ReadAssembly(Path.Combine(dst,"Celeste.dll"))) {
    Require(patched.MainModule.EntryPoint.DeclaringType.FullName=="Celeste.Mod.BOOT","Entry point changed");
    Require(!patched.MainModule.EntryPoint.Body.Instructions.Any(i=>Call(i,"System.Environment","Exit")),"BOOT exit remains");
    Require(!AllMethods(patched.MainModule).Any(m=>m.Body.Instructions.Any(IsGcSetter)),"Written Celeste still contains GC setter");
}
File.WriteAllLines(Path.Combine(dst,"compatibility-audit.txt"),report,new UTF8Encoding(false));
var manifest=new List<string>{"everest-tvos-boot-v1"};
foreach(var name in files.Keys) {
    string file=name+".dll";
    manifest.Add(Hash(Path.Combine(dst,file))+"\t"+file);
}
File.WriteAllLines(Path.Combine(dst,"everest-payload.tsv"),manifest,new UTF8Encoding(false));
Console.WriteLine($"PASS: prepared {files.Count} managed assemblies; source unchanged. Runtime compatibility not verified.");
