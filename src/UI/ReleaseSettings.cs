using AwAUI.UI;
using static AwA.Arc.ArcIcons;
using Arc=AwA.Arc;

namespace AwaConnect.UI;

public sealed partial class Dashboard
{
    private const string Releases="https://github.com/mysteriousmy/AwaConnect/releases";
    private bool checkingRelease;
    private double nextAutoCheck=15;
    private string? seenRelease,releaseError;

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
                if(!automatic && !IsNewer(version))Notify("当前已是最新正式版");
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

    private async Task OpenRelease(bool download)
    {
        var address=ReleaseLink(preferences.Latest,download?preferences.Asset:null);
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
        panel.Children.Add(Box("row end",LinkButton("release-notes","发行说明",()=>_=OpenRelease(false)),
            available?Button(preferences.Asset!=null?"下载新版":"选择安装包",()=>_=OpenRelease(true),null,true):null));
        return panel;
    }
}
