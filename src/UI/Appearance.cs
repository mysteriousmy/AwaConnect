using AwA.Arc;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.UI;
using System.Text;
using static AwA.Arc.ArcIcons;

namespace AwaConnect.UI;

// Both CSS and the cached globe/traffic renderer use this closed palette.
// Never insert arbitrary stored strings into a class, style or drawing command.
internal sealed record SignalPalette(string Key,string Label,string Night,string Day,string Second,string Deep)
{
    public static readonly SignalPalette[] Colors = [
        new("mint","光纤青","#57E6C1","#007464","#84ACFF","#345CB1"),
        new("ocean","海湾蓝","#72BEFF","#1263B4","#58E5D4","#067865"),
        new("iris","星云紫","#BDA3FF","#7040BC","#77DAFF","#146793"),
        new("rose","霓虹粉","#FF94B7","#AD2659","#B7A6FF","#6142BB"),
        new("amber","暖阳橙","#FFB86C","#984700","#FF8FA6","#AA3052"),
        new("lime","极光绿","#B1E679","#426D0F","#72CEFF","#0E668F")
    ];
    public static SignalPalette Find(string? id)=>Array.Find(Colors,v=>v.Key==id)??Colors[0];
    public string Accent(bool dark)=>dark?Night:Day;
    public string Companion(bool dark)=>dark?Second:Deep;
    public static readonly string Css=MakeCss();
    private static string MakeCss()
    {
        var css=new StringBuilder("""
        .safe-viewport.night {
            --ac-base:#090F18; --ac-nav:#0E1621; --ac-paper:#101A26; --ac-dialog:#14202E; --ac-inset:#0B1421;
            --ac-raised:#1B2A3C; --ac-hover:#22364A; --ac-edge:#233245; --ac-stroke:#32475D;
            --ac-ink:#ECF3FC; --ac-muted:#A9BACF; --ac-subtle:#879BB3; --ac-on-accent:#071B24;
            --ac-warning:#FAC177; --ac-warn-bg:#3B3029; --ac-danger:#FF9BAD;
            --ac-danger-bg:#381F2B; --ac-danger-hover:#542937; --ac-danger-edge:#603345;
        }
        .safe-viewport.day {
            --ac-base:#F2F6FA; --ac-nav:#FAFCFE; --ac-paper:#FFFFFF; --ac-dialog:#FFFFFF; --ac-inset:#F2F6FB;
            --ac-raised:#E8EFF7; --ac-hover:#DCE8F4; --ac-edge:#DCE5ED; --ac-stroke:#C2D0DF;
            --ac-ink:#122335; --ac-muted:#465C72; --ac-subtle:#556B80; --ac-on-accent:#FFFFFF;
            --ac-warning:#8E4A02; --ac-warn-bg:#FFF1DB; --ac-danger:#AB2140;
            --ac-danger-bg:#FFF1F3; --ac-danger-hover:#FFE1E5; --ac-danger-edge:#EDBBC5;
        }
        .appearance { gap:16px; }
        .theme-row { gap:10px; }
        .theme-key { flex:1; display:flex; flex-direction:column; justify-content:center; align-items:center;
            min-width:0; gap:8px; padding:13px 0 10px; border-radius:13px; border:1px solid var(--ac-edge);
            background-color:var(--ac-inset); color:var(--ac-muted); }
        .theme-key:hover { background-color:var(--ac-hover); }
        .theme-key.chosen { border-color:var(--ac-accent); background-color:var(--ac-accent-subtle); color:var(--ac-accent); }
        .swatch { display:flex; height:28px; width:28px; border-radius:14px; align-items:center; justify-content:center; color:var(--ac-on-accent); }
        .theme-wave { position:absolute; left:0; top:0; width:100%; height:100%; z-index:80; pointer-events:none; }
        .awa,.safe-viewport,.sidebar,.main,.panel,.hero,.bottom,.viewport,.setting-row,.toast {
            transition:color 230ms ease-out,background-color 230ms ease-out,border-color 230ms ease-out;
        }
        .no-motion,.quiet,.quiet .panel,.quiet .sidebar,.quiet .viewport,.quiet .main,.quiet .bottom,.quiet .setting-row,.quiet .toast {
            transition:none; animation:none;
        }
        """);
        foreach(var hue in Colors)
        {
            Add(true,"night",hue);
            Add(false,"day",hue);
        }
        return css.ToString();
        void Add(bool dark,string appearance,SignalPalette hue)
        {
            string accent=hue.Accent(dark),other=hue.Companion(dark);
            var color=Color.Parse(accent);
            var paper=dark?Color.Parse("#101A26"):Color.White;
            static string Hex(Color c)=>$"#{(int)(c.R*255):x2}{(int)(c.G*255):x2}{(int)(c.B*255):x2}";
            css.AppendLine($$"""
            .safe-viewport.{{appearance}}.ac-{{hue.Key}} {
                --ac-accent:{{accent}}; --ac-companion:{{other}};
                --ac-accent-hover:{{Hex(Color.Lerp(color,dark?Color.White:Color.Black,.20f))}};
                --ac-accent-subtle:{{Hex(Color.Lerp(paper,color,dark?.135f:.105f))}};
                --ac-companion-subtle:{{Hex(Color.Lerp(paper,Color.Parse(other),dark?.155f:.105f))}};
                --ac-accent-edge:{{Hex(Color.Lerp(paper,color,dark?.32f:.29f))}};
            }
            """);
        }
    }
}

public sealed partial class Dashboard
{
    private UiPreferences preferences=new();
    private SignalPalette hue=SignalPalette.Colors[0];
    private bool appearanceReady,savingLook;
    private UiPreferences? waitingLook;
    private readonly Ref<Element> waveRef=new();
    private IDisposable? waveFrame;
    private double waveStart;
    private float wavePhase=1;
    private Color waveColor;
    private static readonly Stroke CircuitStroke=new(1.25f,StrokeCap.Round,StrokeJoin.Round);

    private void SyncPreferences(Snapshot snapshot)
    {
        if(snapshot.Preferences is not { } options)return;
        if(!savingLook)SetLook(options,false);
        if(options.AutoUpdate && !checkingRelease && clock.Elapsed.TotalSeconds>=nextAutoCheck)
        {
            long interval=options.LastAttempt==options.LastSuccess?86400:3600;
            if(options.LastAttempt==0 || snapshot.Now<options.LastAttempt || snapshot.Now-options.LastAttempt>=interval)
                _=CheckRelease(true);
        }
        if(!savingLook && !checkingRelease && sheet==Sheet.None && !busy &&
            !string.IsNullOrEmpty(options.Latest) && IsNewer(options.Latest) &&
            (requestedRelease==options.Latest || options.AutoUpdate && seenRelease!=options.Latest) &&
            snapshot.PairExchange==null && snapshot.Account is not {Pending:true})
            ShowRelease();
    }

    private void SetLook(UiPreferences next,bool animate)
    {
        bool redraw=!appearanceReady||next.Theme!=preferences.Theme||next.Dark!=preferences.Dark||next.Reduced!=reduced;
        appearanceReady=true;
        preferences=next;
        if(!redraw)return;
        reduced=next.Reduced;
        hue=SignalPalette.Find(next.Theme);
        bool dark=next.Dark;
        ArcTheme.Apply(t=>{
            if(dark)t.Dark();else t.Light();
            t.Accent(hue.Accent(dark)).Motion(reduced?ArcMotionLevel.Off:ArcMotionLevel.Full);
        });
        if(Root is { } root)ArcTheme.SetDark(root,dark);
        if(HostWindow is { } window)window.Theme=dark?WindowTheme.Dark:WindowTheme.Light;
        art.SetTheme(hue,dark);
        waveFrame?.Dispose();
        waveFrame=null;
        wavePhase=1;
        if(animate && !reduced && client.IsVisible && Root?.Clock is { } uiClock)
        {
            waveColor=Color.Parse(hue.Accent(dark));
            waveStart=clock.Elapsed.TotalSeconds;
            wavePhase=0;
            waveFrame=uiClock.ScheduleFrame(WaveFrame);
        }
        Invalidate();
    }

    // Coalesce rapid choices while the service is persisting the previous
    // one. A settings write must not cancel or rebase open mapping forms.
    private void ChangeLook(UiPreferences next)
    {
        if(next==preferences)return;
        SetLook(next,next.Theme!=preferences.Theme||next.Dark!=preferences.Dark);
        waitingLook=next;
        SaveLook();
        Invalidate();
    }

    private void SaveLook()
    {
        if(savingLook || waitingLook is not { } next)return;
        savingLook=true;
        waitingLook=null;
        _=SendLook(next);
    }

    private async Task SendLook(UiPreferences next)
    {
        await channel.WaitAsync().ConfigureAwait(false);
        Reply result;
        try
        {
            result=await client.SendAsync(new("preferences"){
                Theme=next.Theme,Dark=next.Dark,Reduced=next.Reduced,AutoUpdate=next.AutoUpdate
            },lifetime.Token).ConfigureAwait(false);
        }
        finally{channel.Release();}
        Ui(()=>{
            savingLook=false;
            if(!result.Ok && waitingLook==null)
            {
                SetLook(state.Preferences??new(),false);
                Notify("外观与更新设置未保存，请检查本机服务版本及文件权限",true);
            }
            if(waitingLook!=null)SaveLook();
            else _=RefreshAsync();
        });
    }

    private Node Appearance()
    {
        var gallery=Box("panel padded appearance",Section("外观",T(hue.Label,"small fg-mint")),
            Box("row setting-row",Box("stack grow tight",T("深色模式","strong"),
                T(preferences.Dark?"深色背景，适合夜间使用":"浅色背景，适合明亮环境","small muted")),
                new Switch{Id="dark-mode",Rest=new(){{"aria-label","深色模式"}},Checked=preferences.Dark,
                    CheckedChanged=v=>ChangeLook(preferences with {Dark=v})}));
        int columns=compact||mobile?3:6;
        for(int i=0;i<SignalPalette.Colors.Length;i+=columns)
        {
            var row=Box("row theme-row");
            foreach(var tone in SignalPalette.Colors.AsSpan(i,columns))
            {
                bool selected=tone.Key==hue.Key;
                var swatch=Box("swatch",selected?Glyph(Check,17):null);
                swatch.Style=$"background-color:{tone.Accent(preferences.Dark)};";
                var item=Click("ac-"+tone.Key,tone.Label,"click theme-key"+(selected?" chosen":""),
                    ()=>ChangeLook(preferences with {Theme=tone.Key}),swatch,T(tone.Label,"small strong"));
                item.Attributes["aria-pressed"]=selected?"true":"false";
                row.Children.Add(item);
            }
            gallery.Children.Add(row);
        }
        gallery.Children.Add(Box("row setting-row",Box("stack grow tight",T("减少动效","strong"),
            T("关闭轨迹、主题切换和页面过渡动画。","small muted")),
            new Switch{Id="reduce-motion",Rest=new(){{"aria-label","减少动效"}},Checked=reduced,
                CheckedChanged=v=>ChangeLook(preferences with {Reduced=v})}));
        return gallery;
    }

    // A packet fans out over five linked routes. The frame clock only
    // invalidates this transparent drawing layer, never the layout tree.
    private void WaveFrame()
    {
        waveFrame=null;
        wavePhase=client.IsVisible&&!reduced ? Math.Clamp((float)((clock.Elapsed.TotalSeconds-waveStart)/.64),0,1):1;
        if(wavePhase>=1 || !IsMounted){if(IsMounted)Invalidate();return;}
        if(waveRef.Current is DrawingSurfaceElement wave)wave.InvalidatePaint();
        waveFrame=Root?.Clock?.ScheduleFrame(WaveFrame);
    }
    private void DrawWave(DrawingSurfacePaintContext c)
    {
        var b=c.ContentBox;
        var d=c.DrawingContext;
        if(b.Width<=5||b.Height<=5)return;
        d.Save();
        d.Translate(b.X,b.Y);
        var origin=new Point(b.Width*.45f,b.Height*.5f);
        for(int path=0;path<8;path++)
        {
            float t=Math.Clamp((wavePhase-.022f*(path%4))*1.08f,0,1);
            float opacity=MathF.Sin(t*MathF.PI);
            if(opacity<=0)continue;
            float progress=1-MathF.Pow(1-t,2.25f);
            float dx=path<4?-1:1;
            float dy=(path%4-1.5f);
            var junction=new Point(origin.X+dx*b.Width*(.05f+.032f*(path%3)),origin.Y+dy*b.Height*.066f);
            var turn=new Point(junction.X+dx*b.Width*.15f,junction.Y+dy*b.Height*.204f);
            var end=new Point(dx<0?-8:b.Width+8,turn.Y);
            Point At(float n){
                var a=n<.24f?origin:n<.68f?junction:turn;
                var z=n<.24f?junction:n<.68f?turn:end;
                float s=Math.Clamp(n<.24f?n/.24f:n<.68f?(n-.24f)/.44f:(n-.68f)/.32f,0,1);
                return new Point(a.X+(z.X-a.X)*s,a.Y+(z.Y-a.Y)*s);
            }
            var head=At(progress);
            var prev=head;
            for(int j=1;j<=14;j++)
            {
                var next=At(progress-j*.015f);
                d.DrawLine(prev,next,waveColor.WithAlpha((15-j)*.035f*opacity),CircuitStroke);
                prev=next;
            }
            d.FillCircle(head,9,waveColor.WithAlpha(.11f*opacity));
            d.FillCircle(head,3,waveColor.WithAlpha(.84f*opacity));
            if(progress>.24f)d.FillCircle(junction,2.5f,waveColor.WithAlpha(.28f*opacity));
            if(progress>.68f)d.FillCircle(turn,2.5f,waveColor.WithAlpha(.32f*opacity));
        }
        d.Restore();
    }
}
