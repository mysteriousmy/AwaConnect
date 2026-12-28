using AwAUI;
using AwAUI.Graphics;
using AwAUI.Render;
using AwAUI.UI;

namespace AwaConnect.UI;

/// <summary>All geometry is local. No map tiles, external fonts or tracking resources.</summary>
internal sealed class NetworkArt
{
    private static Color C(string value) => Color.Parse(value);
    private static readonly Stroke Hairline = new(0.85f, StrokeCap.Round, StrokeJoin.Round);
    private static readonly Stroke Fine = new(1.25f, StrokeCap.Round, StrokeJoin.Round);
    private static readonly Stroke Ribbon = new(2.3f, StrokeCap.Round, StrokeJoin.Round);
    private Color Mint,Blue,PulseHead,Grid,Star,Ground;
    private GradientStop[] Background=[],Atmosphere=[],Orb=[],Shade=[],Mist=[],Halo=[],Ray=[],Upload=[],Download=[];

    public void SetTheme(SignalPalette hue,bool dark)
    {
        Mint=C(hue.Accent(dark));
        Blue=C(hue.Companion(dark));
        PulseHead=Color.Lerp(Mint,dark?Color.White:Color.Black,.45f);
        Grid=dark?C("#2A374599"):C("#CAD7E1C0");
        Star=Blue.WithAlpha(.22f);
        Ground=dark?C("#0B182B"):C("#FAFCFF");
        var surf=Color.Lerp(Ground,Mint,dark?.065f:.08f);
        var rim=Color.Lerp(Ground,Blue,.1f);
        var tint=Color.Lerp(Mint,Blue,.42f);
        Background=[new(0,surf),new(.49f,Color.Lerp(surf,rim,.3f)),new(1,Ground)];
        Atmosphere=[new(0,Mint.WithAlpha(.22f)),new(.62f,Mint.WithAlpha(.12f)),new(1,Blue.WithAlpha(0))];
        Orb=[new(0,rim),new(.6f,Color.Lerp(Ground,tint,.18f)),new(.88f,Color.Lerp(Ground,Mint,.30f)),
            new(.96f,Color.Lerp(Ground,Mint,.44f)),new(1,Color.Lerp(Ground,Mint,.75f))];
        Shade=[new(0,Ground.WithAlpha(0)),new(.65f,Ground.WithAlpha(.21f)),new(1,Ground.WithAlpha(.8f))];
        Mist=[new(0,surf),new(.38f,surf.WithAlpha(.84f)),new(.7f,surf.WithAlpha(0)),new(1,Ground.WithAlpha(0))];
        Halo=[new(0,PulseHead.WithAlpha(.72f)),new(.26f,Mint.WithAlpha(.37f)),new(1,Mint.WithAlpha(0))];
        Ray=[new(0,tint.WithAlpha(0)),new(.23f,tint.WithAlpha(.54f)),new(.55f,PulseHead.WithAlpha(.88f)),new(1,Blue.WithAlpha(.15f))];
        Upload=[new(0,Blue.WithAlpha(.30f)),new(1,Blue.WithAlpha(0))];
        Download=[new(0,Mint.WithAlpha(.34f)),new(1,Mint.WithAlpha(0))];
        cached=default;plate=null;
    }

    private readonly record struct Orbit(Point Start, Point Control, Point End)
    {
        internal Point At(float t)
        {
            float u = 1-t;
            return new(u*u*Start.X+2*u*t*Control.X+t*t*End.X, u*u*Start.Y+2*u*t*Control.Y+t*t*End.Y);
        }
    }

    private Size cached;
    private CircleInstance[] dots = [];
    private LineSegment[] lines = [];
    private Orbit[] paths = [];
    private Point center;
    private float radius;
    public float Motion { get; set; }
    private Bitmap? plate;
    private Size plateSize;
    private float plateScale;
    private bool settle;
    public bool Resizing { get; private set; }
    public void Settle() => settle=true;
    // AwAUI compares drawing delegates by reference when retaining a display list.
    public Action<DrawingSurfacePaintContext> Backdrop { get; }
    public Action<DrawingSurfacePaintContext> Pulse { get; }

    public NetworkArt()
    {
        SetTheme(SignalPalette.Colors[0],true);
        Backdrop=DrawBackdrop;
        Pulse=DrawPulse;
        Total=new(this);
    }

    internal static void Logo(DrawingSurfacePaintContext context)
    {
        var dc = context.DrawingContext;
        var b = context.ContentBox;
        dc.Save();
        dc.Translate(b.X,b.Y);
        float scale=Math.Min(b.Width,b.Height)/36;
        var matrix=System.Numerics.Matrix3x2.CreateScale(scale);
        dc.Transform(in matrix);
        var left = new PathBuilder().MoveTo(3,26).LineTo(12,8).QuadTo(new(14,4),new(16,8))
            .LineTo(24,24).QuadTo(new(27,30),new(30,24)).LineTo(33,18).ToPath();
        var right = new PathBuilder().MoveTo(3,26).QuadTo(new(6,32),new(10,26))
            .LineTo(18,12).QuadTo(new(22,5),new(26,12)).LineTo(33,26).ToPath();
        var signature = new Stroke(4.7f,StrokeCap.Round,StrokeJoin.Round);
        dc.StrokePath(right,C("#4F9CFF"),signature);
        dc.StrokePath(left,C("#56EAC7"),signature);
        dc.Restore();
    }

    private void Prepare(Size size)
    {
        if (cached == size) return;
        cached = size;
        float w=size.Width, h=size.Height;
        radius = Math.Min(w*.23f, h*.7f);
        center = new(w-Math.Min(w*.252f,h*1.05f),h*.605f);
        float r=radius;
        Point P(float x,float y)=>new(center.X+r*x,center.Y+r*y);
        paths=[
            new(P(-1.84f,.42f), P(-1.15f,-1.11f), P(.21f,-.18f)),
            new(P(-.78f,.14f), P(.04f,-1.45f), P(1.68f,-.38f)),
            new(P(-1.53f,.82f), P(.03f,.15f), P(1.8f,-.84f)),
            new(P(-.35f,-.77f),P(.68f,-.35f),P(1.04f,.66f)),
            new(P(-1.22f,-.76f),P(-.33f,.6f),P(1.25f,.18f)),
        ];
        var matrix = new List<CircleInstance>(5000);
        var strokes = new List<LineSegment>(320);
        var random = new Random(275);
        for(float x=w*.3f; x<w+1; x+=18)
        for(float y=8; y<h; y+=18)
        {
            var dx=x-center.X;
            var dy=y-center.Y;
            if(dx*dx+dy*dy>r*r) matrix.Add(new(new(x,y),.78f,Star));
        }
        for(int i=0;i<110;i++)
        {
            float x=(float)(w*(.4+random.NextDouble()*.6)),y=(float)random.NextDouble()*h;
            if(MathF.Pow(x-center.X,2)+MathF.Pow(y-center.Y,2)>r*r)
                matrix.Add(new(new(x,y),(float)random.NextDouble()+.4f,Blue.WithAlpha(random.Next(28,125)/255f)));
        }
        // Orthographic projection of a gently tilted spherical point lattice.
        // Vary the density and alpha by smooth fields, leaving channels between bands.
        var nodes = new List<Point>();
        float tilt=-.26f,cs=MathF.Cos(tilt),sn=MathF.Sin(tilt);
        int rows=Math.Clamp((int)(r*.8f),42,124);
        for(int j=1;j<rows;j++){
            float lat=MathF.PI*(j/(float)rows-.5f);
            float v=MathF.Sin(lat),latR=MathF.Cos(lat);
            int columns=Math.Max(9,(int)(latR*rows*1.01f));
            for(int i=0;i<=columns;i++){
                float lon=MathF.PI*((i+(j%2)*.42f)/(columns+1)-.5f);
                float u=MathF.Sin(lon)*latR;
                float z=MathF.Cos(lon)*latR;
                float x=u*cs-v*sn, y=u*sn+v*cs;
                var p=P(x,y);
                if(p.Y < -2 || p.Y>h+2)continue;
                float noise=.32f*MathF.Sin(9*lon+3*MathF.Cos(lat*7)) + .24f*MathF.Cos(13*lat+2*lon) +
                    .17f*MathF.Sin(18*lon+5*lat)+.13f*MathF.Cos(22*lat-11*lon)+.14f*MathF.Sin(34*lat+18*lon);
                float band=Math.Clamp(.5f+noise*1.9f,0,1);
                float light=Math.Clamp(.86f-.54f*x-.22f*y,0,1);
                byte alpha=(byte)(18+light*(36+174*band));
                var col=Color.Lerp(Blue,Mint,(float)light).WithAlpha(alpha/255f);
                matrix.Add(new(p,.48f+z*(.55f+band*.43f),col));
                if(random.NextDouble()<.009 && band>.35f && z>.22f)nodes.Add(p);
            }
        }
        foreach(var p in nodes){
            matrix.Add(new(p,1.8f,PulseHead.WithAlpha(.75f)));
            foreach(var q in nodes.Where(q=>q.X>p.X && Dist(p,q)<r*.48f).OrderBy(q=>Dist(p,q)).Take(3))
                strokes.Add(new(p,q));
        }
        dots=matrix.ToArray();
        lines=strokes.ToArray();
    }

    private static float Dist(Point x,Point y)=>MathF.Sqrt(MathF.Pow(x.X-y.X,2)+MathF.Pow(x.Y-y.Y,2));

    private void DrawBackdrop(DrawingSurfacePaintContext context)
    {
        var b=context.ContentBox;
        if(b.Width<8||b.Height<8)return;
        var size=new Size(b.Width,b.Height);
        // During a live window drag, reuse the previous image for small
        // width changes. The last frame always gets a full-resolution pass.
        Resizing=plate!=null && !settle && b.Height==plateSize.Height &&
            b.Width!=plateSize.Width && Math.Abs(plateSize.Width-b.Width)<plateSize.Width*.10f;
        if(Resizing)
        {
            context.DrawingContext.DrawImage(plate!,b);
            return;
        }
        settle=false;
        Prepare(size);
        // The static point lattice costs thousands of draw commands if it
        // is re-rasterized every frame. Keep one local, DPI-aware surface.
        float scale=Math.Min(Math.Clamp(context.Scale,1,3),MathF.Sqrt(1_200_000/(b.Width*b.Height)));
        if(plate==null || size!=plateSize || scale!=plateScale)
        {
            var pixels=new PixelSize((int)MathF.Ceiling(b.Width*scale),(int)MathF.Ceiling(b.Height*scale));
            using var recording=new DrawingContext();
            Scene(recording,size);
            using var renderer=new SoftwareRenderBackend { RasterThreads=1 };
            using var target=(BitmapRenderTarget)renderer.CreateOffscreenTarget(pixels,scale);
            target.Render(recording.Finish(),new RenderOptions(Ground));
            var bitmap=new Bitmap(pixels);
            target.Bitmap.CopyTo(bitmap);
            // AwAUI display lists own references to the previous bitmap until
            // their last frame is retired. Never free those pixels mid-frame.
            plate=bitmap;
            plateSize=size;
            plateScale=scale;
        }
        context.DrawingContext.DrawImage(plate,b);
    }

    private void Scene(DrawingContext dc,Size b)
    {
        var box=new Rect(0,0,b.Width,b.Height);
        var mid=center;
        var end=new Point(b.Width,b.Height);
        dc.FillRect(box,new LinearGradientBrush(Point.Zero,end,Background));
        dc.FillRect(box,new RadialGradientBrush(mid,radius*1.66f,Atmosphere));
        dc.FillCircle(mid,radius,new RadialGradientBrush(mid,radius,Orb));
        dc.FillCircle(mid,radius,new LinearGradientBrush(new(mid.X-radius,0),new(mid.X+radius,0),Shade));
        for(int n=1;n<=4;n++){
            float ring=radius*(1+n*.132f);
            var path=new PathBuilder().AddCircle(mid,ring).ToPath();
            dc.StrokePath(path,Blue.WithAlpha((45-6*n)/255f),Hairline);
        }
        dc.FillCircles(dots);
        dc.DrawLines(lines,new Paint(PulseHead.WithAlpha(.22f)),Hairline);
        foreach(var arc in paths)
        {
            var path=new PathBuilder().MoveTo(arc.Start).QuadTo(arc.Control,arc.End).ToPath();
            dc.StrokePath(path,new LinearGradientBrush(arc.Start,arc.End,Ray),Hairline);
        }
        foreach(var (route,t) in new (int,float)[]{(0,.25f),(0,.69f),(1,.08f),(1,.64f),(2,.44f),(2,.83f),(3,.68f),(4,.52f)}){
            var p=paths[route].At(t);
            dc.FillCircle(p,17,new RadialGradientBrush(p,17,Halo));
            dc.StrokePath(new PathBuilder().AddCircle(p,6.5f).ToPath(), Mint.WithAlpha(.52f),Hairline);
            dc.FillCircle(p,3,PulseHead);
        }
        dc.FillRect(box,new LinearGradientBrush(Point.Zero,new(b.Width,0),Mist));
    }

    private void DrawPulse(DrawingSurfacePaintContext context)
    {
        var dc=context.DrawingContext;
        var b=context.ContentBox;
        if(plate==null)return;
        dc.Save();
        dc.Translate(b.X,b.Y);
        if(b.Width!=plateSize.Width || b.Height!=plateSize.Height)
            dc.Transform(System.Numerics.Matrix3x2.CreateScale(b.Width/plateSize.Width,b.Height/plateSize.Height));
        for (int i=0;i<paths.Length;i++)
        {
            var route=paths[i];
            float t=(Motion*(1+.07f*i)+i*.36f)%1;
            var head=route.At(t);
            dc.FillCircle(head,9,new RadialGradientBrush(head,9,Halo));
            dc.FillCircle(head,2,PulseHead);
            var previous=head;
            for(int n=1;n<=9 && n*.009f<t;n++)
            {
                var next=route.At(t-n*.009f);
                dc.DrawLine(next,previous,PulseHead.WithAlpha((185-n*20)/255f),Fine);
                previous=next;
            }
        }
        dc.Restore();
    }

    // One fixed-size history per trusted key, sampled by the existing
    // status poll. All graphs reuse this instance's theme and drawing code.
    internal sealed class History
    {
        internal const int Samples = 60;
        private readonly double[] down = new double[Samples], up = new double[Samples];
        private long lastTick;
        private PeerTraffic last;
        private bool started;
        private int cursor=Samples-1;
        private double peak;
        public long Seen { get; set; }
        public int Version { get; private set; }
        public double ReceiveRate => down[cursor];
        public double SendRate => up[cursor];
        public double Scale { get; private set; } = 1024;
        public bool HasTraffic => peak>0;
        public Action<DrawingSurfacePaintContext> Plot { get; }
        public Action<DrawingSurfacePaintContext> Spark { get; }

        public History(NetworkArt art)
        {
            Plot=context=>art.DrawTraffic(context,this,false);
            Spark=context=>art.DrawTraffic(context,this,true);
        }

        internal double At(bool download,int index) =>
            (download?down:up)[(cursor+1+index)%Samples];

        public void Sample(PeerTraffic bytes,long stamp)
        {
            if(started)
            {
                double seconds=System.Diagnostics.Stopwatch.GetElapsedTime(lastTick,stamp).TotalSeconds;
                if(seconds<.65)return;
                int slots=(int)Math.Clamp(Math.Round(seconds),1,Samples);
                // A counter reset starts a fresh baseline, including a
                // legacy service for which we only have live session totals.
                bool reset=bytes.Sent<last.Sent || bytes.Received<last.Received;
                double received=reset?0:(bytes.Received-last.Received)/seconds;
                double sent=reset?0:(bytes.Sent-last.Sent)/seconds;
                if(peak>0 || received>0 || sent>0)
                {
                    bool rescale=false;
                    for(int i=0;i<slots;i++)
                    {
                        cursor=(cursor+1)%Samples;
                        rescale|=down[cursor]>=peak || up[cursor]>=peak;
                        down[cursor]=up[cursor]=0;
                    }
                    down[cursor]=received;
                    up[cursor]=sent;
                    double next=rescale?Math.Max(down.Max(),up.Max()):Math.Max(peak,Math.Max(received,sent));
                    if(peak!=next)
                    {
                        peak=next;
                        Scale=peak==0?1024:Math.Max(1024,Math.Pow(2,Math.Ceiling(Math.Log2(peak*1.15))));
                    }
                    Version++;
                }
            }
            started=true;
            lastTick=stamp;
            last=bytes;
        }
    }

    public History Total { get; private set; }
    private readonly Dictionary<string,History> peers=new(StringComparer.Ordinal);
    private readonly List<string> removed=[];
    private long sampleId,lastUptime;
    private string identity="";
    public History? ForPeer(string id)=>peers.GetValueOrDefault(id);

    public void ClearTraffic()
    {
        peers.Clear();
        removed.Clear();
        Total=new(this);
        lastUptime=0;
        identity="";
    }

    public void Sample(Snapshot snapshot)=>Sample(snapshot,System.Diagnostics.Stopwatch.GetTimestamp());
    internal void Sample(Snapshot snapshot,long stamp)
    {
        if(identity!=snapshot.Id || snapshot.Uptime<lastUptime)ClearTraffic();
        identity=snapshot.Id;
        lastUptime=snapshot.Uptime;
        Total.Sample(new(snapshot.Totals.Sent,snapshot.Totals.Received),stamp);
        sampleId++;
        foreach(var peer in snapshot.Devices)
        {
            if(!peer.Trusted)continue;
            if(!peers.TryGetValue(peer.Id,out var graph))peers.Add(peer.Id,graph=new(this));
            graph.Seen=sampleId;
            var counters=peer.Contact?.Traffic;
            if(counters==null && peer.Contact!=null)
            {
                // An older daemon only reports open streams.
                long sent=0,received=0;
                foreach(var s in snapshot.Sessions)
                    if(s.Peer==peer.Id && s.Protocol!="catalog"){sent+=s.Sent;received+=s.Received;}
                counters=new(sent,received);
            }
            graph.Sample(counters??default,stamp);
        }
        foreach(var (id,history) in peers)
            if(history.Seen!=sampleId)removed.Add(id);
        foreach(var id in removed)peers.Remove(id);
        removed.Clear();
    }

    private readonly Point[] points=new Point[History.Samples];
    private void DrawTraffic(DrawingSurfacePaintContext context,History history,bool mini)
    {
        var dc=context.DrawingContext;
        var b=context.ContentBox;
        float w=b.Width-6,h=b.Height-8;
        if(w<20||h<8)return;
        dc.Save();
        dc.Translate(b.X+3,b.Y+4);
        if(!mini)
            for(int i=0;i<4;i++)
                dc.DrawLine(new(0,i*h/3),new(w,i*h/3),Grid,Hairline);
        void Curve(bool download,Color color,GradientStop[] stops)
        {
            for(int i=0;i<History.Samples;i++)
                points[i]=new(w*i/(History.Samples-1),h-(float)(h*history.At(download,i)/history.Scale));
            var paint=new Paint(new LinearGradientBrush(Point.Zero,new Point(0,h),stops));
            dc.DrawSmoothCurve(points,new Paint(color),mini?Fine:Ribbon,h,paint);
            dc.FillCircle(points[^1],mini?1.6f:2.8f,color);
        }
        Curve(false,Blue,Upload);
        Curve(true,Mint,Download);
        dc.Restore();
    }
}
