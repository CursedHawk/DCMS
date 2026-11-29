using Dcms.Plugins.Analytics;
using Dcms.Plugins.Articles;
using Dcms.Plugins.AudioLibrary;
using Dcms.Plugins.Blog;
using Dcms.Plugins.Branding;
using Dcms.Plugins.Carousel;
using Dcms.Plugins.DynamicApps;
using Dcms.Plugins.UserAuth;
using Dcms.Plugins.Events;
using Dcms.Plugins.Facebook;
using Dcms.Plugins.FileDownloads;
using Dcms.Plugins.Forms;
using Dcms.Plugins.Functions;
using Dcms.Plugins.GoogleAnalytics;
using Dcms.Plugins.ImageGallery;
using Dcms.Plugins.Instagram;
using Dcms.Plugins.Chat;
using Dcms.Plugins.LiveChat;
using Dcms.Plugins.Roster;
using Dcms.Plugins.Search;
using Dcms.Plugins.VideoGallery;
using Dcms.Plugins.VideoStreaming;
using Dcms.Plugins.VisitorAuth;
using Dcms.Plugins.WebSockets;
using Dcms.Plugins.YouTube;
using Dcms.PluginSdk.Runtime;

namespace Dcms.Plugins.All;

public static class DcmsPluginSet
{
    /// <summary>Registers the full built-in plugin set. Single source of truth for both content-api (runtime) and admin-api (catalog).</summary>
    public static PluginRegistryBuilder AddAll(this PluginRegistryBuilder builder) => builder
        .Add<ArticlesPlugin>()
        .Add<AnalyticsPlugin>()
        .Add<AudioLibraryPlugin>()
        .Add<BlogPlugin>()
        .Add<BrandingPlugin>()
        .Add<CarouselPlugin>()
        .Add<DynamicAppsPlugin>()
        .Add<UserAuthPlugin>()
        .Add<EventsPlugin>()
        .Add<FacebookPlugin>()
        .Add<FileDownloadsPlugin>()
        .Add<FormsPlugin>()
        .Add<FunctionsPlugin>()
        .Add<GoogleAnalyticsPlugin>()
        .Add<ImageGalleryPlugin>()
        .Add<InstagramPlugin>()
        .Add<LiveChatPlugin>()
        .Add<ChatPlugin>()
        .Add<RosterPlugin>()
        .Add<SearchPlugin>()
        .Add<VideoGalleryPlugin>()
        .Add<VideoStreamingPlugin>()
        .Add<VisitorAuthPlugin>()
        .Add<WebSocketsPlugin>()
        .Add<YouTubePlugin>();
}
