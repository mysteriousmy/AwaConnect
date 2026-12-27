using AwAUI.UI;
using static AwA.Arc.ArcIcons;
using Arc=AwA.Arc;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private const string Releases="https://github.com/mysteriousmy/AwaConnect/releases";
    private bool checkingRelease;
    private double nextAutoCheck=15;
    private string? seenRelease,requestedRelease,releaseError;
    private UiPreferences releasePreview=new();

    private static bool IsNewer(string? latest)
    {
        var current=UiVersions.Client.Split('-',2);
        return latest!=null && Version.TryParse(latest,out var available) &&
            Version.TryParse(current[0],out var installed) &&
            (available>installed || available==installed && current.Length>1);
    }

    internal static Uri ReleaseLink(string? version,string? asset)
    {
        if(version is not {Length:>0 and <32} || !Version.TryParse(version,out var parsed)
            || parsed.Build<0 || parsed.Revision>=0 || version!=parsed.ToString())
            return new(Releases+"/latest");
        if(asset is not {Length:>0 and <=155} || !asset.StartsWith($"AwaConnect-{version}-",StringComparison.Ordinal)
            || asset.Contains("..",StringComparison.Ordinal) ||
            !asset.All(ch=>char.IsAsciiLetterOrDigit(ch)||ch is '-' or '_' or '.'))
            return new($"{Releases}/tag/v{version}");
        return new($"{Releases}/download/v{version}/{asset}");
    }

    private async Task CheckRelease(bool automatic)
    {
        if(checkingRelease || lifetime.IsCancellationRequested)return;
        checkingRelease=true;
        nextAutoCheck=clock.Elapsed.TotalSeconds+3600;
        if(!automatic)releaseError=null;
        Invalidate();
        var response=await client.SendAsync(new("updates"){Automatic=automatic},lifetime.Token).ConfigureAwait(false);
        Ui(()=>{
            checkingRelease=false;
            if(response.Ok)
            {
                releaseError=null;
                string version=response.Read("latest");
                if(!automatic){
                    requestedRelease=IsNewer(version)?version:null;
                    if(requestedRelease==null)Notify("当前已是最新正式版");
                }
            }
            else releaseError=response.Error switch {
                "update_timeout"=>"检查超时，请稍后重试。",
                "rate_limited"=>"GitHub 暂时限制了请求，请稍后再试。",
                "invalid_release"=>"发行信息不完整，请在 GitHub 核对。",
                "control_busy"=>"另一客户端正在检查，请稍后刷新。",
                _=>"暂时无法访问 GitHub，请检查网络连接。"
            };
            _=RefreshAsync();
            Invalidate();
        });
    }

    private void ShowRelease()
    {
        requestedRelease=null;
        seenRelease=preferences.Latest;
        // A later background check must not change the download behind a dialog.
        releasePreview=preferences;
        Open(Sheet.ReleaseNotes);
    }

    private Node ReleaseDialog()
    {
        var release=releasePreview;
        var notes=Box("stack connection-stats",T("本次更新","strong"));
        if(string.IsNullOrWhiteSpace(release.ReleaseNotes))
            notes.Children.Add(T("暂无更新摘要，可查看 GitHub 上的完整发行说明。","paragraph"));
        else foreach(var line in release.ReleaseNotes.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries).Take(6))
            notes.Children.Add(Box("row",T("•","fg-mint"),T(line,"grow paragraph")));
        return Box("stack form",
            Box("row",Box("tile mint",Glyph(RefreshCw,20,"fg-mint")),
                Box("stack tight grow",T("AwaConnect  v"+release.Latest,"strong fg-mint"),
                    T("当前版本 v"+UiVersions.Client,"small muted"))),
            notes,
            LinkButton("release-full","查看完整发行说明",()=>_=OpenRelease(false,release)),
            T("将在浏览器中打开 GitHub。下载不会中断连接。","small muted"),
            Actions(release.Asset!=null?"下载新版":"选择安装包",()=>{CloseSheet();_=OpenRelease(true,release);},back:"稍后"));
    }

    private async Task OpenRelease(bool download,UiPreferences? preview=null)
    {
        var release=preview??preferences;
        var address=ReleaseLink(release.Latest,download?release.Asset:null);
        try
        {
            if(await Platform.Launcher.LaunchUriAsync(address,lifetime.Token).ConfigureAwait(false))return;
        }
        catch(Exception e) when(e is not OutOfMemoryException){}
        Ui(()=>_=CopyAsync(address.AbsoluteUri));
    }

    private Node ReleaseSettings()
    {
        bool available=IsNewer(preferences.Latest);
        string title=checkingRelease?"正在检查…":available?"可更新至 "+preferences.Latest:
            preferences.LastSuccess==0?"尚未检查":"已是最新版本";
        string checkedAt=preferences.LastSuccess>0?"上次成功检查 "+Labels.LocalTime(preferences.LastSuccess,"MM-dd HH:mm"):"仅检查 GitHub 正式版";
        var panel=Box("panel padded",Section("应用更新",T("v"+UiVersions.Client,"small muted")),
            Box("row setting-row",Box("stack tight grow",T(title,available?"strong fg-mint":"strong"),T(checkedAt,"small muted")),
                Button("检查更新",()=>_=CheckRelease(false),null,disabled:checkingRelease)),
            Box("row setting-row",Box("stack tight grow",T("自动检查更新","strong"),
                T("界面打开时每天检查一次，不会自动安装或中断连接。","small muted")),
                new Arc.Switch{Id="auto-update",Rest=new(){{"aria-label","自动检查更新"}},Checked=preferences.AutoUpdate,
                    CheckedChanged=v=>ChangeLook(preferences with {AutoUpdate=v})}));
        if(releaseError!=null)panel.Children.Add(Warning(releaseError));
        panel.Children.Add(Box("row end",LinkButton("release-notes",available?"查看更新内容":"发行说明",()=>{if(available)ShowRelease();else _=OpenRelease(false);}),
            available?Button(preferences.Asset!=null?"下载新版":"选择安装包",()=>_=OpenRelease(true),null,true):null));
        return panel;
    }
}
