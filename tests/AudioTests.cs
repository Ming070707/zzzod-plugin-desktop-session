using System;
internal static class AudioTests {
    static void Check(bool value) { if(!value) throw new Exception("Unexpected audio state"); }
    static void Main() {
        Check(!BackgroundAudio.ShouldMute(false,true,false,true));
        Check(BackgroundAudio.ShouldMute(false,false,false,true));
        Check(BackgroundAudio.ShouldMute(true,true,false,true));
        Check(BackgroundAudio.ShouldMute(false,true,true,true));
        Check(BackgroundAudio.ShouldMute(false,true,false,false));
        var state=new MuteState();
        bool normal=false, silent=true, late=false;
        int writes=0;
        Action<bool> update=delegate(bool value){ normal=value; writes++; };
        state.Apply("normal",true,()=>normal,update);
        state.Apply("normal",true,()=>normal,update);
        state.Apply("silent",true,()=>silent,value=>silent=value);
        state.Apply("late",true,()=>late,value=>late=value);
        Check(normal && late && silent && state.Pending && writes==1);
        state.Apply("normal",false,()=>normal,update);
        state.Apply("silent",false,()=>silent,value=>silent=value);
        state.Apply("late",false,()=>late,value=>late=value);
        Check(!normal && !late && silent && !state.Pending && writes==2);
        state.Apply("normal",false,()=>normal,update);
        Check(writes==2);
        var live=new System.Collections.Generic.HashSet<string>{"a","silent"};
        state.Apply("rdp","a",true,live,()=>normal,update);
        state.Apply("rdp","silent",true,live,()=>silent,value=>silent=value);
        live.Remove("a");
        state.Apply("rdp","silent",false,live,()=>silent,value=>silent=value);
        Check(silent && state.Pending);
        bool other=true;
        state.Apply("different","b",false,live,()=>other,v=>other=v);
        Check(other && state.Pending);
        live.Add("new");
        state.Apply("rdp","new",false,live,()=>normal,update);
        Check(!normal && !state.Pending && silent && other);
        state.Apply("rdp","new",true,live,()=>normal,update);
        state.Apply("rdp","new",false,live,()=>normal,v=>{});
        Check(normal && state.Pending);
        state.Apply("rdp","new",false,live,()=>normal,update);
        Check(!normal && !state.Pending);
        Console.WriteLine("PASS audio policy + replacement + retry + user mute");
    }
}
