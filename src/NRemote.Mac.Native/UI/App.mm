#import <AppKit/AppKit.h>
#import <QuartzCore/QuartzCore.h>
#import <Metal/Metal.h>
#import <ServiceManagement/ServiceManagement.h>
#include "../Interop/nremote_mac.h"
#include "../Platform/Display.h"
#include <algorithm>
#include <cmath>
#include <cstring>
#include <memory>

#include "UiCommon.h"
using namespace nr::ui;

namespace {
NSTableView* listTable(id<NSTableViewDataSource,NSTableViewDelegate> owner,NSString* name,CGFloat height){
    auto table=[[NSTableView alloc]initWithFrame:NSZeroRect];table.headerView=nil;table.delegate=owner;table.dataSource=owner;
    table.rowHeight=height;table.intercellSpacing=NSMakeSize(0,7);table.backgroundColor=NSColor.whiteColor;
    table.allowsMultipleSelection=NO;table.allowsEmptySelection=YES;
    table.selectionHighlightStyle=NSTableViewSelectionHighlightStyleRegular;
    auto col=[[NSTableColumn alloc]initWithIdentifier:name];col.resizingMask=NSTableColumnAutoresizingMask;
    [table addTableColumn:col];table.columnAutoresizingStyle=NSTableViewUniformColumnAutoresizingStyle;return table;
}
NSView* collectionPage(NSString* title,NSString* subtitle,NSTableView* table,NSView* footer,NSTextField** emptyOut,NSString* emptyText){
    auto card=painted(0xffffff,12,true);
    auto header=column(@[heading(title),caption(subtitle)]);header.spacing=6;
    auto scroll=[NSScrollView new];scroll.documentView=table;scroll.hasVerticalScroller=YES;scroll.drawsBackground=NO;scroll.borderType=NSNoBorder;
    auto body=[NSView new];fill(body,scroll,0);
    auto empty=caption(emptyText);empty.alignment=NSTextAlignmentCenter;empty.translatesAutoresizingMaskIntoConstraints=NO;
    [body addSubview:empty];
    [NSLayoutConstraint activateConstraints:@[[empty.centerXAnchor constraintEqualToAnchor:body.centerXAnchor],
        [empty.centerYAnchor constraintEqualToAnchor:body.centerYAnchor],[empty.widthAnchor constraintLessThanOrEqualToAnchor:body.widthAnchor]]];
    *emptyOut=empty;
    for(NSView* v in @[header,body,footer]){v.translatesAutoresizingMaskIntoConstraints=NO;[card addSubview:v];}
    [NSLayoutConstraint activateConstraints:@[
        [header.leadingAnchor constraintEqualToAnchor:card.leadingAnchor constant:20],[header.trailingAnchor constraintEqualToAnchor:card.trailingAnchor constant:-20],
        [header.topAnchor constraintEqualToAnchor:card.topAnchor constant:20],
        [body.leadingAnchor constraintEqualToAnchor:header.leadingAnchor],[body.trailingAnchor constraintEqualToAnchor:header.trailingAnchor],
        [body.topAnchor constraintEqualToAnchor:header.bottomAnchor constant:16],[body.bottomAnchor constraintEqualToAnchor:footer.topAnchor constant:-14],
        [footer.leadingAnchor constraintEqualToAnchor:header.leadingAnchor],[footer.trailingAnchor constraintEqualToAnchor:header.trailingAnchor],
        [footer.bottomAnchor constraintEqualToAnchor:card.bottomAnchor constant:-18]]];
    return card;
}
}
@interface NRMain : NSObject<NSApplicationDelegate,NSWindowDelegate,NSTableViewDataSource,NSTableViewDelegate>
@property(nonatomic) NrMacUiCallback callback;
@property(nonatomic,strong) NSWindow* window;
@property(nonatomic,strong) NSTextField* status;
@property(nonatomic,strong) NSTextField* hostState;
@property(nonatomic,strong) NSTextField* ip;
@property(nonatomic,strong) NSTableView* devices;
@property(nonatomic,strong) NSArray<NSDictionary*>* deviceRows;
@property(nonatomic,strong) NSView* emptyDevices;
@property(nonatomic,strong) NSTextField* deviceCount;
@property(nonatomic,strong) NSView* discoveryPanel;
@property(nonatomic,strong) NSView* connectionPanel;
@property(nonatomic,strong) NSView* trustPanel;
@property(nonatomic,strong) NSView* enginePanel;
@property(nonatomic,strong) NSArray<NSButton*>* navigation;
@property(nonatomic,strong) NSTextField* pageSubtitle;
@property(nonatomic,strong) NSTableView* trustTable;
@property(nonatomic,strong) NSTableView* engineTable;
@property(nonatomic,strong) NSArray<NSDictionary*>* trustRows;
@property(nonatomic,strong) NSArray<NSDictionary*>* engineRows;
@property(nonatomic,strong) NSTextField* trustEmpty;
@property(nonatomic,strong) NSTextField* engineEmpty;
@property(nonatomic,strong) NSTextField* engineState;
@property(nonatomic,strong) NSButton* recoverDisplay;
@property(nonatomic,strong) NSButton* revokeButton;
@property(nonatomic,strong) NSButton* manageAccessButton;
@property(nonatomic,strong) NSMenuItem* loginItem;
@property(nonatomic,strong) NSStatusItem* statusItem;
@property(nonatomic,strong) NSMenuItem* lowLatencyItem;
@property(nonatomic,strong) NSButton* fingerprintButton;
@property(nonatomic,strong) NSButton* cancelConnect;
@property(nonatomic) NSInteger workspace;
@property(nonatomic) BOOL connecting;
@property(nonatomic) BOOL viewerActive;
@property(nonatomic,strong) NSTextField* pageTitle;
@property(nonatomic,strong) NSTextField* localName;
@property(nonatomic,strong) NSTextField* localAddresses;
@property(nonatomic,strong) NSTextField* permissionState;
@property(nonatomic,strong) NSView* hostDot;
@property(nonatomic,strong) NSButton* selectedConnect;
@property(nonatomic,strong) NSPopUpButton* displays;
@property(nonatomic,strong) NSPopUpButton* fps;
@property(nonatomic,strong) NSPopUpButton* codec;
@property(nonatomic,strong) NSPopUpButton* bitrate;
@property(nonatomic,strong) NSButton* hostButton;
@property(nonatomic,strong) NSButton* connectButton;
@property(nonatomic,strong) NSButton* disconnectButton;
@property(nonatomic,strong) NSPopUpButton* fileMenu;
@property(nonatomic) BOOL fileSupported;
@property(nonatomic) BOOL fileBusy;
@property(nonatomic,strong) NSButton* desktopButton;
@property(nonatomic,strong) NSButton* control;
@property(nonatomic,strong) NSButton* clipboard;
@property(nonatomic) BOOL clipboardSupported,audioSupported;
@property(nonatomic,strong) NSButton* audio;
@property(nonatomic,strong) NSPopUpButton* follow;
@property(nonatomic,strong) NSButton* followDpi;
@property(nonatomic,strong) NSButton* requestScale;
@property(nonatomic,strong) NSButton* superScreen;
@property(nonatomic,strong) NSTextField* peer;
@property(nonatomic,strong) NSAlert* approval;
@property(nonatomic) int64_t approvalId;
@property(nonatomic) BOOL hostRunning;
@property(nonatomic) BOOL hasPeer;
@property(nonatomic) BOOL hasStream;
@property(nonatomic) BOOL config;
@property(nonatomic) BOOL dpi;
@property(nonatomic) BOOL virtualScreen;
@property(nonatomic) BOOL terminating;
@property(nonatomic) NSInteger startupState;
@end
@implementation NRMain
-(void)emit:(int32_t)kind text:(NSString*)text a:(int64_t)a b:(int64_t)b {
    if(_callback)_callback(kind,text.UTF8String,a,b);
}
-(void)showMain:(id)sender {
    [_window makeKeyAndOrderFront:nil];[NSApp activateIgnoringOtherApps:YES];
}
-(void)toggleLogin:(id)sender {
    SMAppService* service=SMAppService.mainAppService;
    NSError* error=nil;
    BOOL registered=service.status==SMAppServiceStatusEnabled||service.status==SMAppServiceStatusRequiresApproval;
    BOOL ok=registered?[service unregisterAndReturnError:&error]:[service registerAndReturnError:&error];
    _loginItem.state=service.status==SMAppServiceStatusEnabled?NSControlStateValueOn:NSControlStateValueOff;
    _status.stringValue=ok?(service.status==SMAppServiceStatusRequiresApproval?@"请在系统设置的登录项中批准 NRemote。":registered?@"已关闭登录时启动。":@"已启用登录时启动。"):(error.localizedDescription?:@"更新登录项失败");
    [self showMain:nil];
}
-(void)disconnectHost:(id)sender{[self emit:17 text:@"" a:0 b:0];}
-(void)toggleLowLatency:(id)sender {
    NSUserDefaults* defaults=NSUserDefaults.standardUserDefaults;
    BOOL enabled=![defaults boolForKey:@"LowLatencyPresentation"];
    [defaults setBool:enabled forKey:@"LowLatencyPresentation"];
    _lowLatencyItem.state=enabled?NSControlStateValueOn:NSControlStateValueOff;
    SetLowLatencyPresentation(enabled);
}
-(void)applicationDidFinishLaunching:(NSNotification*)note {
    [NSUserDefaults.standardUserDefaults registerDefaults:@{@"LowLatencyPresentation":@YES}];
    auto bar=[NSMenu new];auto appItem=[NSMenuItem new];[bar addItem:appItem];
    auto menu=[[NSMenu alloc]initWithTitle:@"NRemote"];appItem.submenu=menu;NSApp.mainMenu=bar;
    auto show=[[NSMenuItem alloc]initWithTitle:@"打开主窗口" action:@selector(showMain:) keyEquivalent:@"1"];show.target=self;[menu addItem:show];
    _loginItem=[[NSMenuItem alloc]initWithTitle:@"登录时启动 NRemote" action:@selector(toggleLogin:) keyEquivalent:@""];
    _loginItem.target=self;_loginItem.state=SMAppService.mainAppService.status==SMAppServiceStatusEnabled?NSControlStateValueOn:NSControlStateValueOff;[menu addItem:_loginItem];
    auto stop=[[NSMenuItem alloc]initWithTitle:@"断开当前被控连接" action:@selector(disconnectHost:) keyEquivalent:@""];stop.target=self;[menu addItem:stop];
    _lowLatencyItem=[[NSMenuItem alloc]initWithTitle:@"低延迟呈现（关闭垂直同步）" action:@selector(toggleLowLatency:) keyEquivalent:@""];
    _lowLatencyItem.target=self;_lowLatencyItem.state=[NSUserDefaults.standardUserDefaults boolForKey:@"LowLatencyPresentation"]?NSControlStateValueOn:NSControlStateValueOff;
    [menu addItem:_lowLatencyItem];
    [menu addItem:NSMenuItem.separatorItem];
    auto quit=[[NSMenuItem alloc]initWithTitle:@"退出 NRemote" action:@selector(terminate:) keyEquivalent:@"q"];quit.target=NSApp;[menu addItem:quit];
    // The template preserves the same connection mark on either menu-bar
    // appearance. No new service or lifetime policy is introduced here.
    NSImage* menuIcon=[NSImage imageNamed:@"NRemoteMenuTemplate"];
    if(menuIcon){
        [menuIcon setTemplate:YES];menuIcon.size=NSMakeSize(18,18);
        _statusItem=[NSStatusBar.systemStatusBar statusItemWithLength:NSVariableStatusItemLength];
        _statusItem.button.image=menuIcon;
        _statusItem.button.toolTip=@"NRemote";
        [_statusItem.button setAccessibilityLabel:@"NRemote"];
        auto statusMenu=[[NSMenu alloc]initWithTitle:@"NRemote"];
        auto reveal=[[NSMenuItem alloc]initWithTitle:@"打开 NRemote" action:@selector(showMain:) keyEquivalent:@""];
        reveal.target=self;[statusMenu addItem:reveal];
        auto disconnect=[[NSMenuItem alloc]initWithTitle:@"断开当前被控连接" action:@selector(disconnectHost:) keyEquivalent:@""];
        disconnect.target=self;[statusMenu addItem:disconnect];
        [statusMenu addItem:NSMenuItem.separatorItem];
        auto exit=[[NSMenuItem alloc]initWithTitle:@"退出 NRemote" action:@selector(terminate:) keyEquivalent:@""];
        exit.target=NSApp;[statusMenu addItem:exit];_statusItem.menu=statusMenu;
    }
    _window=[[NSWindow alloc] initWithContentRect:NSMakeRect(0,0,1040,690)
        styleMask:NSWindowStyleMaskTitled|NSWindowStyleMaskClosable|NSWindowStyleMaskMiniaturizable|NSWindowStyleMaskResizable
        backing:NSBackingStoreBuffered defer:NO];
    _window.title=@"NRemote";_window.minSize=NSMakeSize(900,650);_window.delegate=self;
    auto content=_window.contentView;content.appearance=[NSAppearance appearanceNamed:NSAppearanceNameAqua];
    auto sidebar=painted(0x162238),work=painted(0xf4f6fa);
    sidebar.translatesAutoresizingMaskIntoConstraints=NO;work.translatesAutoresizingMaskIntoConstraints=NO;
    [content addSubview:sidebar];[content addSubview:work];
    [NSLayoutConstraint activateConstraints:@[
        [sidebar.leadingAnchor constraintEqualToAnchor:content.leadingAnchor],[sidebar.topAnchor constraintEqualToAnchor:content.topAnchor],
        [sidebar.bottomAnchor constraintEqualToAnchor:content.bottomAnchor],[sidebar.widthAnchor constraintEqualToConstant:232],
        [work.leadingAnchor constraintEqualToAnchor:sidebar.trailingAnchor],[work.trailingAnchor constraintEqualToAnchor:content.trailingAnchor],
        [work.topAnchor constraintEqualToAnchor:content.topAnchor],[work.bottomAnchor constraintEqualToAnchor:content.bottomAnchor]]];
    auto brandIcon=[[NSImageView alloc]initWithFrame:NSZeroRect];
    brandIcon.image=[NSImage imageNamed:@"NRemoteBrand"]?:NSApp.applicationIconImage;
    brandIcon.imageScaling=NSImageScaleProportionallyUpOrDown;
    [brandIcon.widthAnchor constraintEqualToConstant:42].active=YES;
    [brandIcon.heightAnchor constraintEqualToConstant:42].active=YES;
    auto title=heading(@"NRemote",21);title.textColor=NSColor.whiteColor;
    auto subtitle=caption(@"局域网远程桌面");subtitle.textColor=rgb(0xaebbd0);
    auto brandText=column(@[title,subtitle]);brandText.spacing=3;
    auto brand=row(@[brandIcon,brandText]);brand.spacing=12;
    auto navTitle=caption(@"工作区");navTitle.textColor=rgb(0x899bb7);
    _navigation=@[navButton(@"  局域网设备",@"desktopcomputer",0,self,@selector(selectWorkspace:)),
                  navButton(@"  可信设备",@"lock.shield",1,self,@selector(selectWorkspace:)),
                  navButton(@"  本机显示与引擎",@"display",2,self,@selector(selectWorkspace:))];
    auto navStack=column(_navigation);navStack.spacing=3;
    for(NSButton* b in _navigation)[b.widthAnchor constraintEqualToAnchor:navStack.widthAnchor].active=YES;
    auto top=column(@[brand,navTitle,navStack]);top.spacing=12;
    [navStack.widthAnchor constraintEqualToAnchor:top.widthAnchor].active=YES;
    auto hostCard=painted(0x202e46,12);
    auto localTitle=caption(@"本机设备");localTitle.textColor=rgb(0xb4c7ff);
    _localName=heading(NSProcessInfo.processInfo.hostName,15);_localName.textColor=NSColor.whiteColor;
    _localName.maximumNumberOfLines=2;_localName.lineBreakMode=NSLineBreakByTruncatingTail;
    _localAddresses=caption(@"");_localAddresses.textColor=rgb(0xaebbd0);
    _hostState=caption(_startupState==3?@"被控服务未启用":@"正在初始化设备身份");_hostState.textColor=NSColor.whiteColor;
    _hostDot=painted(0x93a0b3,4);[_hostDot.widthAnchor constraintEqualToConstant:8].active=YES;[_hostDot.heightAnchor constraintEqualToConstant:8].active=YES;
    _hostButton=primary(_startupState==3?@"启用局域网被控":@"正在初始化...",self,@selector(toggleHost:));
    auto explanation=caption(@"关闭窗口后继续运行");explanation.textColor=rgb(0xaebbd0);
    auto hostStack=column(@[localTitle,_localName,_localAddresses,row(@[_hostDot,_hostState]),_hostButton,explanation]);hostStack.spacing=10;
    fill(hostCard,hostStack,13);
    [_hostButton.widthAnchor constraintEqualToAnchor:hostStack.widthAnchor].active=YES;
    [_localName.widthAnchor constraintLessThanOrEqualToAnchor:hostStack.widthAnchor].active=YES;
    [_localAddresses.widthAnchor constraintLessThanOrEqualToAnchor:hostStack.widthAnchor].active=YES;
    auto permissions=painted(0x202e46,12);
    auto permTitle=caption(@"系统权限");permTitle.textColor=rgb(0xb4c7ff);
    _permissionState=caption(@"检查权限中");_permissionState.textColor=rgb(0xaebbd0);
    auto screen=button(@"屏幕录制权限",self,@selector(screenPermission:));
    auto ax=button(@"辅助功能权限",self,@selector(inputPermission:));
    auto permStack=column(@[permTitle,_permissionState,screen,ax]);permStack.spacing=8;fill(permissions,permStack,13);
    [screen.widthAnchor constraintEqualToAnchor:permStack.widthAnchor].active=YES;
    [ax.widthAnchor constraintEqualToAnchor:permStack.widthAnchor].active=YES;
    auto footer=caption(@"LAN ONLY  ·  NRemote");footer.textColor=rgb(0x899bb7);
    auto bottom=column(@[hostCard,permissions,footer]);bottom.spacing=12;
    [hostCard.widthAnchor constraintEqualToAnchor:bottom.widthAnchor].active=YES;
    [permissions.widthAnchor constraintEqualToAnchor:bottom.widthAnchor].active=YES;
    top.translatesAutoresizingMaskIntoConstraints=NO;bottom.translatesAutoresizingMaskIntoConstraints=NO;
    [sidebar addSubview:top];[sidebar addSubview:bottom];
    [NSLayoutConstraint activateConstraints:@[
        [top.leadingAnchor constraintEqualToAnchor:sidebar.leadingAnchor constant:18],[top.trailingAnchor constraintEqualToAnchor:sidebar.trailingAnchor constant:-18],
        [top.topAnchor constraintEqualToAnchor:sidebar.topAnchor constant:24],
        [bottom.leadingAnchor constraintEqualToAnchor:sidebar.leadingAnchor constant:18],[bottom.trailingAnchor constraintEqualToAnchor:sidebar.trailingAnchor constant:-18],
        [bottom.bottomAnchor constraintEqualToAnchor:sidebar.bottomAnchor constant:-18],[bottom.topAnchor constraintGreaterThanOrEqualToAnchor:top.bottomAnchor constant:20]]];

    _pageTitle=heading(@"设备中心",28);
    _pageSubtitle=caption(@"发现设备、建立安全连接与管理本机远程访问");
    auto headerText=column(@[_pageTitle,_pageSubtitle]);headerText.spacing=5;
    auto badge=painted(0xe9f6f1,13);
    auto secure=caption(@"仅限局域网");secure.textColor=rgb(0x168568);secure.font=[NSFont systemFontOfSize:12 weight:NSFontWeightSemibold];
    fill(badge,row(@[symbol(@"lock.shield",rgb(0x168568),13),secure]),7);
    auto header=row(@[headerText,spacer(),badge]);
    auto panels=[NSView new];
    _discoveryPanel=[NSView new];_connectionPanel=painted(0xffffff,12,true);
    fill(panels,_discoveryPanel,0);fill(panels,_connectionPanel,0);_connectionPanel.hidden=YES;
    _status=caption(@"正在启动局域网设备发现...");
    _status.maximumNumberOfLines=2;
    auto statusRow=row(@[_status,spacer(),caption(@"NRemote · 私有连接")]);
    header.translatesAutoresizingMaskIntoConstraints=NO;panels.translatesAutoresizingMaskIntoConstraints=NO;statusRow.translatesAutoresizingMaskIntoConstraints=NO;
    [work addSubview:header];[work addSubview:panels];[work addSubview:statusRow];
    [NSLayoutConstraint activateConstraints:@[
        [header.leadingAnchor constraintEqualToAnchor:work.leadingAnchor constant:28],[header.trailingAnchor constraintEqualToAnchor:work.trailingAnchor constant:-28],
        [header.topAnchor constraintEqualToAnchor:work.topAnchor constant:24],
        [panels.leadingAnchor constraintEqualToAnchor:header.leadingAnchor],[panels.trailingAnchor constraintEqualToAnchor:header.trailingAnchor],
        [panels.topAnchor constraintEqualToAnchor:header.bottomAnchor constant:22],[panels.bottomAnchor constraintEqualToAnchor:statusRow.topAnchor constant:-14],
        [statusRow.leadingAnchor constraintEqualToAnchor:header.leadingAnchor],[statusRow.trailingAnchor constraintEqualToAnchor:header.trailingAnchor],
        [statusRow.bottomAnchor constraintEqualToAnchor:work.bottomAnchor constant:-17]]];

    // The device list is a real selectable table, not a hidden device dropdown.
    _ip=[[NSTextField alloc]initWithFrame:NSZeroRect];_ip.placeholderString=@"例如 192.168.1.100";
    _ip.target=self;_ip.action=@selector(connect:);_ip.font=[NSFont systemFontOfSize:14];
    [_ip.widthAnchor constraintGreaterThanOrEqualToConstant:240].active=YES;
    [_ip.heightAnchor constraintGreaterThanOrEqualToConstant:30].active=YES;
    [_ip setContentHuggingPriority:NSLayoutPriorityDefaultLow forOrientation:NSLayoutConstraintOrientationHorizontal];
    _connectButton=primary(@"连接",self,@selector(connect:));[_connectButton.widthAnchor constraintEqualToConstant:100].active=YES;
    _cancelConnect=button(@"取消",self,@selector(disconnect:));_cancelConnect.hidden=YES;
    auto quick=painted(0xffffff,12,true);
    auto quickStack=column(@[heading(@"快速连接"),caption(@"输入被控电脑的局域网 IPv4 地址"),row(@[_ip,_connectButton,_cancelConnect])]);quickStack.spacing=8;
    fill(quick,quickStack,18);
    [quickStack.arrangedSubviews.lastObject.widthAnchor constraintEqualToAnchor:quickStack.widthAnchor].active=YES;
    auto nearby=painted(0xffffff,12,true);
    auto refresh=button(@"刷新设备",self,@selector(scan:));
    _deviceCount=caption(@"0");_deviceCount.textColor=accent();
    auto nearbyHeader=row(@[heading(@"附近设备"),_deviceCount,spacer(),refresh]);
    auto nearbySub=caption(@"自动发现已启用被控的设备");
    _deviceRows=@[];
    _devices=[[NSTableView alloc]initWithFrame:NSZeroRect];_devices.headerView=nil;_devices.delegate=self;_devices.dataSource=self;
    _devices.target=self;_devices.action=@selector(selectDevice:);_devices.doubleAction=@selector(connectSelected:);
    _devices.rowHeight=66;_devices.intercellSpacing=NSMakeSize(0,7);_devices.backgroundColor=NSColor.whiteColor;
    _devices.selectionHighlightStyle=NSTableViewSelectionHighlightStyleRegular;
    _devices.allowsMultipleSelection=NO;_devices.allowsEmptySelection=YES;
    auto col=[[NSTableColumn alloc]initWithIdentifier:@"device"];col.resizingMask=NSTableColumnAutoresizingMask;[_devices addTableColumn:col];_devices.columnAutoresizingStyle=NSTableViewUniformColumnAutoresizingStyle;
    auto scroll=[NSScrollView new];scroll.documentView=_devices;scroll.hasVerticalScroller=YES;scroll.drawsBackground=NO;scroll.borderType=NSNoBorder;
    auto listArea=[NSView new];fill(listArea,scroll,0);
    auto emptyTitle=heading(@"正在寻找附近设备");auto emptyCaption=caption(@"在另一台电脑上打开 NRemote 并启用被控，\n或使用上方 IP 地址直接连接。");
    emptyCaption.alignment=NSTextAlignmentCenter;
    auto emptyIcon=painted(0xf0f3fa,18);[emptyIcon.widthAnchor constraintEqualToConstant:64].active=YES;[emptyIcon.heightAnchor constraintEqualToConstant:64].active=YES;
    auto scanIcon=symbol(@"desktopcomputer.and.arrow.down",rgb(0x8293b3),30);scanIcon.translatesAutoresizingMaskIntoConstraints=NO;[emptyIcon addSubview:scanIcon];
    [NSLayoutConstraint activateConstraints:@[[scanIcon.centerXAnchor constraintEqualToAnchor:emptyIcon.centerXAnchor],[scanIcon.centerYAnchor constraintEqualToAnchor:emptyIcon.centerYAnchor]]];
    auto empty=column(@[emptyIcon,emptyTitle,emptyCaption]);empty.alignment=NSLayoutAttributeCenterX;empty.spacing=12;empty.translatesAutoresizingMaskIntoConstraints=NO;
    _emptyDevices=empty;[listArea addSubview:empty];
    [NSLayoutConstraint activateConstraints:@[[empty.centerXAnchor constraintEqualToAnchor:listArea.centerXAnchor],[empty.centerYAnchor constraintEqualToAnchor:listArea.centerYAnchor],
        [empty.widthAnchor constraintLessThanOrEqualToAnchor:listArea.widthAnchor]]];
    _selectedConnect=primary(@"连接设置",self,@selector(connectSettings:));_selectedConnect.enabled=NO;
    auto listFooter=row(@[caption(@"双击设备直接远控 · 首次连接需配对"),spacer(),_selectedConnect]);
    for(NSView* v in @[nearbyHeader,nearbySub,listArea,listFooter]){v.translatesAutoresizingMaskIntoConstraints=NO;[nearby addSubview:v];}
    [NSLayoutConstraint activateConstraints:@[
        [nearbyHeader.leadingAnchor constraintEqualToAnchor:nearby.leadingAnchor constant:18],[nearbyHeader.trailingAnchor constraintEqualToAnchor:nearby.trailingAnchor constant:-18],[nearbyHeader.topAnchor constraintEqualToAnchor:nearby.topAnchor constant:14],
        [nearbySub.leadingAnchor constraintEqualToAnchor:nearbyHeader.leadingAnchor],[nearbySub.trailingAnchor constraintEqualToAnchor:nearbyHeader.trailingAnchor],[nearbySub.topAnchor constraintEqualToAnchor:nearbyHeader.bottomAnchor constant:4],
        [listArea.leadingAnchor constraintEqualToAnchor:nearbyHeader.leadingAnchor],[listArea.trailingAnchor constraintEqualToAnchor:nearbyHeader.trailingAnchor],[listArea.topAnchor constraintEqualToAnchor:nearbySub.bottomAnchor constant:12],
        [listArea.bottomAnchor constraintEqualToAnchor:listFooter.topAnchor constant:-10],
        [listFooter.leadingAnchor constraintEqualToAnchor:nearbyHeader.leadingAnchor],[listFooter.trailingAnchor constraintEqualToAnchor:nearbyHeader.trailingAnchor],[listFooter.bottomAnchor constraintEqualToAnchor:nearby.bottomAnchor constant:-16]]];
    quick.translatesAutoresizingMaskIntoConstraints=NO;nearby.translatesAutoresizingMaskIntoConstraints=NO;
    [_discoveryPanel addSubview:quick];[_discoveryPanel addSubview:nearby];
    [NSLayoutConstraint activateConstraints:@[
        [quick.leadingAnchor constraintEqualToAnchor:_discoveryPanel.leadingAnchor],[quick.trailingAnchor constraintEqualToAnchor:_discoveryPanel.trailingAnchor],[quick.topAnchor constraintEqualToAnchor:_discoveryPanel.topAnchor],
        [nearby.leadingAnchor constraintEqualToAnchor:quick.leadingAnchor],[nearby.trailingAnchor constraintEqualToAnchor:quick.trailingAnchor],
        [nearby.topAnchor constraintEqualToAnchor:quick.bottomAnchor constant:16],[nearby.bottomAnchor constraintEqualToAnchor:_discoveryPanel.bottomAnchor]]];

    _peer=heading(@"尚未连接其他设备",20);
    _disconnectButton=button(@"断开连接",self,@selector(disconnect:));_disconnectButton.enabled=NO;
    _peer.lineBreakMode=NSLineBreakByTruncatingTail;_peer.maximumNumberOfLines=1;
    [_peer setContentCompressionResistancePriority:NSLayoutPriorityDefaultLow forOrientation:NSLayoutConstraintOrientationHorizontal];
    _fileMenu=[[NSPopUpButton alloc]initWithFrame:NSZeroRect pullsDown:YES];
    [_fileMenu addItemsWithTitles:@[@"文件传输",@"发送本机文件",@"请求远端文件"]];
    for(NSInteger i=1;i<=2;++i){auto item=[_fileMenu itemAtIndex:i];item.tag=i;item.target=self;item.action=@selector(fileAction:);}
    _fileMenu.enabled=NO;
    auto peerHeader=row(@[symbol(@"desktopcomputer",accent(),23),_peer,spacer(),_fileMenu,_disconnectButton]);
    _displays=[[NSPopUpButton alloc]initWithFrame:NSZeroRect pullsDown:NO];_displays.target=self;_displays.action=@selector(followChanged:);
    [_displays addItemWithTitle:@"选择被控显示器"];[_displays.widthAnchor constraintGreaterThanOrEqualToConstant:245].active=YES;
    _codec=[[NSPopUpButton alloc]initWithFrame:NSZeroRect pullsDown:NO];
    _codec.autoenablesItems=NO;[_codec addItemsWithTitles:@[@"自动（优先 HEVC）",@"H.264 · 兼容",@"HEVC Main · 高效",@"HEVC 4:4:4 · 真彩",@"HEVC HDR10 · PQ"]];
    [_codec selectItemAtIndex:0];for(NSInteger i=2;i<5;++i)[_codec itemAtIndex:i].enabled=NO;
    _codec.toolTip=@"自动：HEVC/H.264；真彩与 HDR 需双端支持";
    _fps=[[NSPopUpButton alloc]initWithFrame:NSZeroRect pullsDown:NO];[_fps addItemsWithTitles:@[@"30",@"60",@"90",@"120",@"144"]];[_fps selectItemAtIndex:1];
    _bitrate=[[NSPopUpButton alloc]initWithFrame:NSZeroRect pullsDown:NO];[_bitrate addItemsWithTitles:@[@"8",@"14",@"30",@"50",@"80",@"150"]];[_bitrate selectItemAtIndex:2];
    _control=[NSButton checkboxWithTitle:@"请求键鼠控制" target:nil action:nil];_control.state=NSControlStateValueOn;
    _clipboard=[NSButton checkboxWithTitle:@"允许文本剪贴板" target:nil action:nil];
    _audio=[NSButton checkboxWithTitle:@"系统声音" target:nil action:nil];_audio.toolTip=@"需单独授权，不采集麦克风";
    _clipboard.toolTip=@"需要被控端额外授权；手动同步纯文本，不同步图片或文件。";
    _follow=[[NSPopUpButton alloc]initWithFrame:NSZeroRect pullsDown:NO];[_follow addItemsWithTitles:@[@"保持被控端分辨率",@"跟随主控显示器",@"跟随远控窗口",@"虚拟扩展屏"]];
    _follow.autoenablesItems=NO;_follow.target=self;_follow.action=@selector(followChanged:);
    _followDpi=[NSButton checkboxWithTitle:@"跟随主控 DPI" target:nil action:nil];
    _requestScale=[NSButton checkboxWithTitle:@"允许连接中调整系统缩放" target:nil action:nil];
    _requestScale.toolTip=@"改变被控系统文字和界面大小，不放大视频画面；需要额外授权";
    _superScreen=[NSButton checkboxWithTitle:@"独占超级屏（虚拟主屏）" target:nil action:nil];
    _superScreen.toolTip=@"虚拟屏成为 Windows 主屏并迁移现有窗口；断开恢复。虚拟扩展屏保留原主屏。";
    _desktopButton=primary(@"开始远程桌面",self,@selector(desktop:));_desktopButton.enabled=NO;
    auto displaySettings=column(@[heading(@"显示配置"),caption(@"选择被控显示器与分辨率策略"),_displays,_follow,row(@[_followDpi,_superScreen]),heading(@"系统缩放",15),caption(@"改变被控端界面大小，不放大视频画面"),_requestScale]);displaySettings.spacing=12;
    auto qualitySettings=column(@[heading(@"画质与帧率"),caption(@"实际串流参数以被控端能力为准"),row(@[label(@"编码"),_codec]),caption(@"真彩 / HDR 按双端能力启用"),row(@[label(@"帧率"),_fps,label(@"FPS")]),row(@[label(@"码率"),_bitrate,label(@"Mbps")])]);qualitySettings.spacing=12;
    auto settingGroups=row(@[displaySettings,spacer(),qualitySettings]);settingGroups.alignment=NSLayoutAttributeTop;
    auto actions=row(@[_control,_clipboard,_audio,spacer(),_desktopButton]);
    auto settingsCard=painted(0xf6f8fc,10,true);
    fill(settingsCard,settingGroups,18);
    auto permissionCard=painted(0xecf0ff,10);
    auto permissionTitle=heading(@"连接权限",15);permissionTitle.textColor=accent();
    auto permissionInfo=caption(@"已长期授权的权限直接生效；新增权限需被控端批准。剪贴板仅手动发送或接收。");
    auto permissionCopy=column(@[permissionTitle,permissionInfo]);permissionCopy.spacing=6;
    [permissionInfo.widthAnchor constraintEqualToAnchor:permissionCopy.widthAnchor].active=YES;
    auto permissionRow=row(@[symbol(@"lock.shield",accent(),22),permissionCopy]);permissionRow.alignment=NSLayoutAttributeCenterY;
    fill(permissionCard,permissionRow,16);
    auto connected=column(@[peerHeader,caption(@"已建立加密控制连接 · 可修改连接设置并开启远程桌面"),settingsCard,permissionCard]);connected.spacing=20;
    connected.translatesAutoresizingMaskIntoConstraints=NO;[_connectionPanel addSubview:connected];
    for(NSView* v in @[peerHeader,settingsCard,permissionCard]) [v.widthAnchor constraintEqualToAnchor:connected.widthAnchor].active=YES;
    actions.translatesAutoresizingMaskIntoConstraints=NO;[_connectionPanel addSubview:actions];
    [NSLayoutConstraint activateConstraints:@[
        [actions.leadingAnchor constraintEqualToAnchor:connected.leadingAnchor],
        [actions.trailingAnchor constraintEqualToAnchor:connected.trailingAnchor],
        [actions.bottomAnchor constraintEqualToAnchor:_connectionPanel.bottomAnchor constant:-22]
    ]];
    [NSLayoutConstraint activateConstraints:@[
        [connected.leadingAnchor constraintEqualToAnchor:_connectionPanel.leadingAnchor constant:24],
        [connected.trailingAnchor constraintEqualToAnchor:_connectionPanel.trailingAnchor constant:-24],
        [connected.topAnchor constraintEqualToAnchor:_connectionPanel.topAnchor constant:22],
        [connected.bottomAnchor constraintLessThanOrEqualToAnchor:actions.topAnchor constant:-20]]];
    _trustRows=@[];_engineRows=@[];
    _trustTable=listTable(self,@"trusted",72);
    _fingerprintButton=button(@"复制证书指纹",self,@selector(copySelectedFingerprint:));_fingerprintButton.enabled=NO;
    _manageAccessButton=button(@"管理授权",self,@selector(manageAccess:));_manageAccessButton.enabled=NO;
    _revokeButton=button(@"撤销信任",self,@selector(revokeSelected:));_revokeButton.enabled=NO;
    _revokeButton.bezelColor=rgb(0xba4053);
    NSTextField* trustEmpty=nil;
    _trustPanel=collectionPage(@"已配对的设备",@"通过证书指纹识别设备；可分别管理持久访问权限。",
        _trustTable,row(@[caption(@"撤销后拒绝该设备的被控请求"),spacer(),_fingerprintButton,_manageAccessButton,_revokeButton]),
        &trustEmpty,@"暂无可信设备。完成首次安全配对后会显示在此处。");
    _trustEmpty=trustEmpty;fill(panels,_trustPanel,0);
    _engineTable=listTable(self,@"display",70);
    _engineTable.allowsEmptySelection=YES;
    _engineState=caption(@"尚未检测原生媒体组件");_engineState.maximumNumberOfLines=3;
    NSTextField* engineEmpty=nil;
    _recoverDisplay=button(@"恢复显示",self,@selector(recoverDisplay:));_recoverDisplay.hidden=YES;_recoverDisplay.bezelColor=rgb(0xba4053);
    _enginePanel=collectionPage(@"显示器与硬件能力",@"当前物理渲染像素、刷新率、系统缩放及模式数",
        _engineTable,row(@[_engineState,spacer(),_recoverDisplay,button(@"重新检测",self,@selector(refreshEngine:))]),
        &engineEmpty,@"尚未检测到活动显示器。");
    _engineEmpty=engineEmpty;fill(panels,_enginePanel,0);
    [self updateEnabled];[self updatePermissionState];
    [_window center];[_window makeKeyAndOrderFront:nil];[NSApp activateIgnoringOtherApps:YES];
    auto center=NSWorkspace.sharedWorkspace.notificationCenter;
    [center addObserver:self selector:@selector(systemWillSleep:) name:NSWorkspaceWillSleepNotification object:nil];
    [center addObserver:self selector:@selector(systemDidWake:) name:NSWorkspaceDidWakeNotification object:nil];
    [self emit:1 text:@"" a:0 b:0];
}
-(void)systemWillSleep:(NSNotification*)note{[self emit:19 text:@"" a:0 b:0];}
-(void)systemDidWake:(NSNotification*)note{[self emit:20 text:@"" a:0 b:0];}
-(void)updatePermissionState {
    auto mask=nr_mac_permissions();
    _permissionState.stringValue=[NSString stringWithFormat:@"屏幕录制：%@\n辅助功能：%@",mask&1?@"已授权":@"未授权",mask&2?@"已授权":@"未授权"];
}
-(NSDictionary*)selectedDevice {
    NSInteger index=_devices.selectedRow;
    return index>=0&&index<(NSInteger)_deviceRows.count?_deviceRows[index]:nil;
}
-(NSInteger)numberOfRowsInTableView:(NSTableView*)table {
    if(table==_trustTable)return _trustRows.count;
    if(table==_engineTable)return _engineRows.count;
    return _deviceRows.count;
}
-(NSDictionary*)selectedTrusted {
    NSInteger i=_trustTable.selectedRow;
    return i>=0&&i<(NSInteger)_trustRows.count?_trustRows[i]:nil;
}
-(void)updateTrustActions {
    BOOL enabled=_startupState==3&&[self selectedTrusted]!=nil;
    _fingerprintButton.enabled=enabled;_revokeButton.enabled=enabled;_manageAccessButton.enabled=enabled;
}
-(void)setTrusted:(NSArray<NSDictionary*>*)values {
    if([_trustRows isEqualToArray:values])return;
    NSString* old=[self selectedTrusted][@"id"];_trustRows=[values copy];[_trustTable reloadData];
    _trustEmpty.hidden=values.count!=0;
    NSInteger selected=-1;
    for(NSUInteger i=0;i<values.count;++i)if([values[i][@"id"] isEqual:old]){selected=i;break;}
    if(selected>=0)[_trustTable selectRowIndexes:[NSIndexSet indexSetWithIndex:selected] byExtendingSelection:NO];
    else [_trustTable deselectAll:nil];
    [self updateTrustActions];
}
-(void)setEngine:(NSDictionary*)value {
    NSArray* displays=[value[@"displays"] isKindOfClass:NSArray.class]?value[@"displays"]:@[];
    _engineRows=[displays copy];[_engineTable reloadData];_engineEmpty.hidden=displays.count!=0;
    _engineState.stringValue=value[@"state"]?:@"检测完成";_recoverDisplay.hidden=![value[@"recovery"] boolValue];
}
-(void)copySelectedFingerprint:(id)sender {
    NSString* fingerprint=[self selectedTrusted][@"id"];if(!fingerprint)return;
    [NSPasteboard.generalPasteboard clearContents];
    [NSPasteboard.generalPasteboard setString:fingerprint forType:NSPasteboardTypeString];
    _status.stringValue=@"已复制所选设备的证书指纹。";
}
-(void)manageAccess:(id)sender {
    NSString* fingerprint=[self selectedTrusted][@"id"];if(fingerprint)[self emit:16 text:fingerprint a:0 b:0];
}
-(void)revokeSelected:(id)sender {
    NSString* fingerprint=[self selectedTrusted][@"id"];if(fingerprint)[self emit:9 text:fingerprint a:0 b:0];
}
-(void)refreshEngine:(id)sender{[self emit:10 text:@"" a:0 b:0];}
-(void)recoverDisplay:(id)sender{[self emit:12 text:@"" a:0 b:0];}
-(void)selectWorkspace:(NSButton*)sender{
    _workspace=sender.tag;[self updatePage];
    if(_workspace==2)[self refreshEngine:sender];
}
-(void)updatePage {
    for(NSButton* b in _navigation){
        BOOL selected=b.tag==_workspace;
        b.layer.backgroundColor=rgb(selected?0x3652a8:0x162238).CGColor;
        b.contentTintColor=selected?NSColor.whiteColor:rgb(0xaebbd0);
        b.attributedTitle=[[NSAttributedString alloc]initWithString:b.title attributes:@{
            NSForegroundColorAttributeName:b.contentTintColor,
            NSFontAttributeName:[NSFont systemFontOfSize:13 weight:selected?NSFontWeightSemibold:NSFontWeightMedium]}];
        [b setAccessibilityValue:selected?@"已选中":@""];
    }
    _discoveryPanel.hidden=_workspace!=0||_hasPeer;
    _connectionPanel.hidden=_workspace!=0||!_hasPeer;
    _trustPanel.hidden=_workspace!=1;_enginePanel.hidden=_workspace!=2;
    _pageTitle.stringValue=_workspace==1?@"信任管理":_workspace==2?@"显示与性能":_hasPeer?@"远程桌面设置":@"设备中心";
    _pageSubtitle.stringValue=_workspace==1?@"管理设备身份与配对记录":_workspace==2?@"只读检测本机显示器与媒体组件":_hasPeer?@"设置本次远程桌面的画质、显示与控制权限":@"发现设备、建立安全连接与管理本机远程访问";
}
-(NSView*)tableView:(NSTableView*)table viewForTableColumn:(NSTableColumn*)col row:(NSInteger)index {
    BOOL trust=table==_trustTable,engine=table==_engineTable;
    NSDictionary* d=(trust?_trustRows:engine?_engineRows:_deviceRows)[index];
    auto card=painted(index==table.selectedRow?0xecf0ff:0xf6f8fc,9,true);
    if(index==table.selectedRow)card.layer.borderColor=accent().CGColor;
    auto tile=painted(0xecf0ff,10);[tile.widthAnchor constraintEqualToConstant:42].active=YES;[tile.heightAnchor constraintEqualToConstant:42].active=YES;
    auto display=symbol(trust?@"lock.shield":@"desktopcomputer",accent(),23);display.translatesAutoresizingMaskIntoConstraints=NO;[tile addSubview:display];
    [NSLayoutConstraint activateConstraints:@[[display.centerXAnchor constraintEqualToAnchor:tile.centerXAnchor],[display.centerYAnchor constraintEqualToAnchor:tile.centerYAnchor]]];
    auto name=heading(d[@"name"]?:@"设备",14);name.lineBreakMode=NSLineBreakByTruncatingTail;name.maximumNumberOfLines=1;
    NSString* fingerprint=d[@"id"]?:@"";
    NSString* desc=trust?[NSString stringWithFormat:@"SHA-256  %@…",[fingerprint substringToIndex:MIN(NSUInteger(20),fingerprint.length)]]:
        engine?(d[@"detail"]?:@""):(d[@"address"]?:@"");
    auto detail=column(@[name,caption(desc)]);detail.spacing=4;
    auto available=caption(trust?([d[@"access"] hasPrefix:@"仅配对"]?@"仅配对":@"已长期授权"):engine?(d[@"summary"]?:@""):[d[@"trusted"] boolValue]?@"已配对":@"未配对");
    available.textColor=(trust||engine)?rgb(0x64748b):[d[@"trusted"] boolValue]?rgb(0x168568):rgb(0x64748b);
    if(trust||engine)fill(card,row(@[tile,detail,spacer(),available]),10);
    else fill(card,row(@[tile,detail,spacer(),available,symbol(@"chevron.right",rgb(0x8d99aa),12)]),10);
    return card;
}
-(void)tableViewSelectionDidChange:(NSNotification*)note {
    NSTableView* table=note.object;
    for(NSInteger i=0;i<table.numberOfRows;++i){
        auto card=[table viewAtColumn:0 row:i makeIfNecessary:NO];
        if(!card)continue;
        bool selected=i==table.selectedRow;
        card.layer.backgroundColor=rgb(selected?0xecf0ff:0xf6f8fc).CGColor;
        card.layer.borderColor=(selected?accent():rgb(0xdfe5ef)).CGColor;
    }
    if(table==_devices)[self selectDevice:nil];
    else if(table==_trustTable)[self updateTrustActions];
}
-(void)setDiscovered:(NSArray<NSDictionary*>*)values {
    [self updatePermissionState];
    if([_deviceRows isEqualToArray:values])return;
    NSDictionary* previous=[self selectedDevice];
    NSString* manual=[_ip.stringValue copy];
    _deviceRows=[values copy];[_devices reloadData];
    _deviceCount.stringValue=[NSString stringWithFormat:@"%lu",(unsigned long)values.count];
    _emptyDevices.hidden=values.count!=0;
    NSInteger selected=-1;
    for(NSUInteger i=0;i<values.count;++i)
        if([values[i][@"id"] isEqual:previous[@"id"]]&&[values[i][@"address"] isEqual:previous[@"address"]]){selected=i;break;}
    if(selected>=0)[_devices selectRowIndexes:[NSIndexSet indexSetWithIndex:selected] byExtendingSelection:NO];
    else [_devices deselectAll:nil];
    _selectedConnect.enabled=_startupState==3&&!_hasPeer&&!_connecting&&selected>=0;
    if(![manual isEqualToString:previous[@"address"]])_ip.stringValue=manual;
}
-(void)updateEnabled{
    BOOL ready=_startupState==3;
    _hostButton.enabled=ready||_startupState==2;
    _connectButton.enabled=ready&&!_hasPeer&&!_connecting;_ip.enabled=ready&&!_hasPeer&&!_connecting;
    _devices.enabled=ready&&!_connecting;
    _cancelConnect.hidden=!_connecting;_connectButton.title=_connecting?@"连接中…":@"连接";
    _disconnectButton.enabled=_hasPeer;_fileMenu.enabled=_hasPeer&&_fileSupported&&!_fileBusy;
    _desktopButton.enabled=_hasPeer&&_hasStream&&_displays.numberOfItems>0&&!_viewerActive;
    _desktopButton.title=_viewerActive?@"远程桌面进行中":@"开始远程桌面";
    _selectedConnect.enabled=ready&&!_hasPeer&&!_connecting&&[self selectedDevice]!=nil;
    [self updatePage];
    _displays.enabled=_desktopButton.enabled;_fps.enabled=_desktopButton.enabled;_bitrate.enabled=_desktopButton.enabled;
    _control.enabled=_desktopButton.enabled;
    _clipboard.enabled=_desktopButton.enabled&&_clipboardSupported;
    if(!_clipboardSupported)_clipboard.state=NSControlStateValueOff;
    _audio.enabled=_desktopButton.enabled&&_audioSupported;
    if(!_audioSupported)_audio.state=NSControlStateValueOff;
    _codec.enabled=_desktopButton.enabled&&!_viewerActive;
    id chosen=_displays.selectedItem.representedObject;
    BOOL hevc=[chosen isKindOfClass:NSDictionary.class]&&[chosen[@"hevc"] boolValue];
    [_codec itemAtIndex:2].enabled=hevc;
    [_codec itemAtIndex:3].enabled=[chosen isKindOfClass:NSDictionary.class]&&[chosen[@"hevc444"] boolValue];
    [_codec itemAtIndex:4].enabled=[chosen isKindOfClass:NSDictionary.class]&&[chosen[@"hevcHdr10"] boolValue]&&hdr_screen(_window.screen);
    _requestScale.enabled=_desktopButton.enabled&&!_viewerActive&&[chosen isKindOfClass:NSDictionary.class]&&[chosen[@"canScale"] boolValue];
    if(!_requestScale.enabled)_requestScale.state=NSControlStateValueOff;
    if(_viewerActive){_follow.enabled=NO;_followDpi.enabled=NO;_superScreen.enabled=NO;return;}
    NSDictionary* display=_displays.selectedItem.representedObject;
    BOOL mutableDisplay=[display isKindOfClass:NSDictionary.class]&&[display[@"canChangeMode"] boolValue];
    BOOL mutableDpi=[display isKindOfClass:NSDictionary.class]&&[display[@"canChangeDpi"] boolValue];
    _follow.enabled=_desktopButton.enabled&&_config&&(mutableDisplay||_virtualScreen);
    [_follow itemAtIndex:3].enabled=_virtualScreen;
    if(!_follow.enabled||(!_virtualScreen&&_follow.indexOfSelectedItem==3))[_follow selectItemAtIndex:0];
    _followDpi.enabled=_follow.enabled&&_dpi&&(mutableDpi||_virtualScreen)&&_follow.indexOfSelectedItem>0;
    _superScreen.enabled=_follow.enabled&&_virtualScreen&&(_follow.indexOfSelectedItem==1||_follow.indexOfSelectedItem==2);
    if(!_followDpi.enabled)_followDpi.state=NSControlStateValueOff;
    if(!_superScreen.enabled)_superScreen.state=NSControlStateValueOff;
}
-(void)followChanged:(id)sender{[self updateEnabled];}
-(void)toggleHost:(id)sender{
    if(_startupState==2){_startupState=1;_hostButton.title=@"等待系统授权…";[self updateEnabled];[self emit:18 text:@"" a:0 b:0];return;}
    if(_startupState==3)[self emit:2 text:@"" a:!_hostRunning b:0];
}
-(void)scan:(id)sender{[self emit:3 text:@"" a:0 b:0];}
-(void)screenPermission:(id)sender{nr_mac_request_permission(1);}
-(void)inputPermission:(id)sender{nr_mac_request_permission(2);}
-(void)selectDevice:(id)sender{
    NSDictionary* selected=[self selectedDevice];
    _selectedConnect.enabled=_startupState==3&&!_hasPeer&&!_connecting&&selected!=nil;
    if(selected)_ip.stringValue=selected[@"address"];
}
-(void)connectSelected:(id)sender{
    NSDictionary* selected=[self selectedDevice];if(!selected||_hasPeer||_connecting)return;
    _ip.stringValue=selected[@"address"];[self connectQuick:YES];
}
-(void)connectSettings:(id)sender{
    NSDictionary* selected=[self selectedDevice];if(!selected||_hasPeer||_connecting)return;
    _ip.stringValue=selected[@"address"];[self connectQuick:NO];
}
-(void)connect:(id)sender{[self connectQuick:YES];}
-(void)connectQuick:(BOOL)quick{
    if(_startupState!=3||_hasPeer||_connecting)return;
    NSDictionary* selected=[self selectedDevice];
    NSString* address=[_ip.stringValue stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet];
    if(!address.length)return;
    NSString* pin=@"";
    NSNumber* port=@51191;
    if([selected isKindOfClass:NSDictionary.class]&&[selected[@"address"] isEqualToString:address]){
        pin=selected[@"id"]?:@"";port=selected[@"port"]?:@51191;
    }
    _connecting=YES;[self updateEnabled];
    [self emit:4 text:json(@{@"address":address,@"id":pin,@"port":port,@"quick":@(quick)}) a:0 b:0];
}
-(void)fileAction:(NSMenuItem*)sender {
    if(!_hasPeer||!_fileSupported||_fileBusy||sender.tag<1||sender.tag>2)return;
    _fileBusy=YES;[self updateEnabled];[self emit:13 text:@"" a:sender.tag==1 b:0];
}
-(void)disconnect:(id)sender{[self emit:5 text:@"" a:0 b:0];}
-(void)desktop:(id)sender{
    NSDictionary* display=_displays.selectedItem.representedObject;
    if(_viewerActive||!_desktopButton.enabled||![display isKindOfClass:NSDictionary.class])return;
    [self updateEnabled];
    NSInteger index=_codec.indexOfSelectedItem;
    if(index<0||index>4)return;
    if(index>=2&&![_codec itemAtIndex:index].enabled){
        NSAlert* alert=[NSAlert new];alert.messageText=@"所选画质当前不可用";alert.informativeText=@"请确认双端硬件与显示器支持，或选择其他画质。";[alert beginSheetModalForWindow:_window completionHandler:nil];return;
    }
    uint32_t codec=index==0?([display[@"hevc"] boolValue]?1u:0u):uint32_t(index-1);
    [self emit:6 text:json(@{@"display":display[@"id"],@"fps":@(_fps.titleOfSelectedItem.intValue),
        @"codec":@(codec),@"bitrate":@(_bitrate.titleOfSelectedItem.intValue*1000000),@"input":@(_control.state==NSControlStateValueOn),@"clipboard":@(_clipboard.state==NSControlStateValueOn),@"audio":@(_audio.state==NSControlStateValueOn),
        @"policy":@(_follow.indexOfSelectedItem==3?4:_follow.indexOfSelectedItem),@"dpi":@(_followDpi.state==NSControlStateValueOn),@"scale":@(_requestScale.state==NSControlStateValueOn),
        @"superScreen":@(_superScreen.state==NSControlStateValueOn)}) a:0 b:0];
}
-(BOOL)windowShouldClose:(NSWindow*)sender{
    if(!_terminating&&!_approval)[sender orderOut:nil];return NO;
}
-(BOOL)applicationShouldHandleReopen:(NSApplication*)sender hasVisibleWindows:(BOOL)visible{
    [self showMain:nil];return YES;
}
-(BOOL)applicationShouldTerminateAfterLastWindowClosed:(NSApplication*)sender{return NO;}
-(NSApplicationTerminateReply)applicationShouldTerminate:(NSApplication*)sender{
    if(!_terminating){_terminating=YES;[self emit:7 text:@"" a:0 b:0];}return NSTerminateCancel;
}
@end
static NRMain* mainController;

@interface NRFilePanel : NSObject<NSWindowDelegate>
@property(nonatomic) NSInteger role;
@property(nonatomic) BOOL active;
@property(nonatomic,strong) NSPanel* window;
@property(nonatomic,strong) NSTextField* fileName;
@property(nonatomic,strong) NSTextField* status;
@property(nonatomic,strong) NSTextField* amount;
@property(nonatomic,strong) NSProgressIndicator* progress;
@property(nonatomic,strong) NSButton* cancel;
@property(nonatomic,strong) NSSavePanel* picker;
@property(nonatomic) int64_t pickerId;
@end
@implementation NRFilePanel
-(instancetype)initWithRole:(NSInteger)role {
    if(!(self=[super init]))return nil;
    _role=role;
    _window=[[NSPanel alloc]initWithContentRect:NSMakeRect(0,0,500,270)
        styleMask:NSWindowStyleMaskTitled|NSWindowStyleMaskClosable backing:NSBackingStoreBuffered defer:NO];
    _window.title=role==0?@"NRemote · 被控端文件传输":@"NRemote · 文件传输";
    _window.releasedWhenClosed=NO;_window.hidesOnDeactivate=NO;_window.delegate=self;
    auto content=_window.contentView;content.appearance=[NSAppearance appearanceNamed:NSAppearanceNameAqua];
    _fileName=heading(@"文件传输",18);_fileName.maximumNumberOfLines=1;_fileName.lineBreakMode=NSLineBreakByTruncatingTail;
    _status=label(@"等待确认…");_status.maximumNumberOfLines=2;
    _amount=caption(@"");
    _progress=[NSProgressIndicator new];_progress.indeterminate=NO;_progress.minValue=0;_progress.maxValue=100;_progress.style=NSProgressIndicatorStyleBar;
    [_progress.heightAnchor constraintEqualToConstant:12].active=YES;
    auto text=caption(@"独立双向 TLS · 单文件最多 64 GiB · 不覆盖已有文件");
    auto note=caption(@"校验通过才保存；传输失败或未收到确认时，请核对接收端。");
    note.maximumNumberOfLines=2;
    _cancel=button(@"关闭",self,@selector(cancelTransfer:));
    auto actions=row(@[spacer(),_cancel]);
    auto stack=column(@[_fileName,text,_status,_progress,_amount,note,actions]);stack.spacing=12;
    fill(content,stack,20);
    for(NSView* v in @[_fileName,_status,_progress,_amount,note,actions])
        [v.widthAnchor constraintEqualToAnchor:stack.widthAnchor].active=YES;
    return self;
}
-(void)cancelTransfer:(id)sender {
    if(!_active){[_window orderOut:nil];return;}
    _status.stringValue=@"正在取消传输…";_cancel.enabled=NO;
    if(mainController.callback)mainController.callback(15,"",_role,0);
}
-(BOOL)windowShouldClose:(NSWindow*)sender{[self cancelTransfer:nil];return NO;}
-(void)show {
    if(!_window.visible){[_window center];[_window makeKeyAndOrderFront:nil];[NSApp activateIgnoringOtherApps:YES];}
}
@end
static NRFilePanel* filePanels[2];
static NRFilePanel* filePanel(int32_t role){
    if(role<0||role>1)return nil;
    if(!filePanels[role])filePanels[role]=[[NRFilePanel alloc]initWithRole:role];
    return filePanels[role];
}


int32_t nr_mac_ui_run(NrMacUiCallback callback,uint32_t deferred_identity){
    if(!NSThread.isMainThread||!callback)return -1;
    @autoreleasepool {
        [NSApplication sharedApplication];[NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
        mainController=[NRMain new];mainController.callback=callback;mainController.startupState=deferred_identity?1:3;NSApp.delegate=mainController;
        [NSApp run];
        if(mainController.statusItem)[NSStatusBar.systemStatusBar removeStatusItem:mainController.statusItem];
        [NSWorkspace.sharedWorkspace.notificationCenter removeObserver:mainController];NSApp.delegate=nil;mainController=nil;return 0;
    }
}
void nr_mac_ui_startup(int32_t state,const char* message){
    NSString* s=str(message);dispatch_async(dispatch_get_main_queue(),^{
        if(!mainController||mainController.terminating)return;
        mainController.startupState=state;
        mainController.status.stringValue=s?:@"";
        mainController.hostState.stringValue=state==3?@"被控服务未启用":state==2?@"设备身份未就绪":@"等待设备身份";
        mainController.hostButton.title=state==3?@"启用局域网被控":state==2?@"授权设备身份 / 重试":@"正在初始化…";
        [mainController updateEnabled];
    });
}
void nr_mac_ui_status(const char* text){NSString* s=str(text);dispatch_async(dispatch_get_main_queue(),^{mainController.status.stringValue=s?:@"";});}
void nr_mac_ui_host(int32_t running,const char* state){
    NSString* s=str(state);dispatch_async(dispatch_get_main_queue(),^{mainController.hostRunning=running!=0;
        mainController.hostButton.title=running?@"停止被控":@"启用局域网被控";mainController.hostState.stringValue=s?:@"";
        uint32_t color=!running?0x93a0b3:0x4dd3aa;
        if(running&&[s containsString:@"失败"])color=0xff8492;
        else if(running&&[s containsString:@"授权"])color=0xffc264;
        mainController.hostDot.layer.backgroundColor=rgb(color).CGColor;
        mainController.hostButton.bezelColor=running?rgb(0xba4053):accent();});
}
void nr_mac_ui_devices(const char* value){
    NSString* s=str(value);dispatch_async(dispatch_get_main_queue(),^{
        id values=parse(s);if(![values isKindOfClass:NSArray.class])return;
        [mainController setDiscovered:values];
    });
}
void nr_mac_ui_trusted(const char* value){
    NSString* s=str(value);dispatch_async(dispatch_get_main_queue(),^{
        id values=parse(s);if([values isKindOfClass:NSArray.class])[mainController setTrusted:values];
    });
}
void nr_mac_ui_engine(const char* value){
    NSString* s=str(value);dispatch_async(dispatch_get_main_queue(),^{
        id values=parse(s);if([values isKindOfClass:NSDictionary.class])[mainController setEngine:values];
    });
}
void nr_mac_ui_connecting(int32_t active){
    dispatch_async(dispatch_get_main_queue(),^{mainController.connecting=active!=0;[mainController updateEnabled];});
}
void nr_mac_ui_viewer(int32_t active){
    dispatch_async(dispatch_get_main_queue(),^{mainController.viewerActive=active!=0;[mainController updateEnabled];});
}
void nr_mac_ui_local(const char* name,const char* addresses){
    NSString* n=str(name),*a=str(addresses);dispatch_async(dispatch_get_main_queue(),^{
        mainController.localName.stringValue=n?:@"";mainController.localAddresses.stringValue=a?:@"";
    });
}
void nr_mac_ui_peer(const char* value){
    NSString* s=str(value);dispatch_async(dispatch_get_main_queue(),^{
        NSDictionary* d=parse(s);if(![d isKindOfClass:NSDictionary.class])return;
        mainController.hasPeer=[d[@"connected"] boolValue];mainController.workspace=0;mainController.hasStream=[d[@"stream"] boolValue];
        mainController.fileSupported=[d[@"files"] boolValue];
        if(!mainController.hasPeer)mainController.fileBusy=NO;
        mainController.audioSupported=[d[@"audio"] boolValue];mainController.clipboardSupported=[d[@"clipboard"] boolValue];mainController.config=[d[@"config"] boolValue];mainController.dpi=[d[@"dpi"] boolValue];mainController.virtualScreen=[d[@"virtualDisplay"] boolValue];
        mainController.peer.stringValue=d[@"name"]?:@"尚未连接其他设备";
        [mainController.displays removeAllItems];
        NSArray* list=[d[@"displays"] isKindOfClass:NSArray.class]?d[@"displays"]:@[];
        for(NSDictionary* display in list){[mainController.displays addItemWithTitle:display[@"label"]];
            mainController.displays.lastItem.representedObject=display;}
        [mainController updateEnabled];
        if(!mainController.hasPeer)return;
        NSDictionary* preset=[d[@"preset"] isKindOfClass:NSDictionary.class]?d[@"preset"]:nil;
        NSInteger selected=-1;
        if(preset)for(NSInteger i=0;i<mainController.displays.numberOfItems;++i)
            if([[mainController.displays itemAtIndex:i].representedObject[@"id"] isEqual:preset[@"display"]]){selected=i;break;}
        BOOL exact=selected>=0;
        if(selected<0)for(NSInteger i=0;i<mainController.displays.numberOfItems;++i)
            if([[mainController.displays itemAtIndex:i].representedObject[@"primary"] boolValue]){selected=i;break;}
        if(selected>=0)[mainController.displays selectItemAtIndex:selected];
        mainController.control.state=!preset||[preset[@"input"] boolValue]?NSControlStateValueOn:NSControlStateValueOff;
        mainController.clipboard.state=preset&&[preset[@"clipboard"] boolValue]?NSControlStateValueOn:NSControlStateValueOff;
        mainController.audio.state=preset&&[preset[@"audio"] boolValue]?NSControlStateValueOn:NSControlStateValueOff;
        mainController.requestScale.state=preset&&[preset[@"scale"] boolValue]?NSControlStateValueOn:NSControlStateValueOff;
        NSInteger policy=preset?[preset[@"policy"] integerValue]:0;
        [mainController.follow selectItemAtIndex:policy==4&&mainController.virtualScreen?3:std::clamp(policy,NSInteger(0),NSInteger(2))];
        [mainController updateEnabled];
        mainController.followDpi.state=mainController.followDpi.enabled&&[preset[@"dpi"] boolValue]?NSControlStateValueOn:NSControlStateValueOff;
        mainController.superScreen.state=mainController.superScreen.enabled&&[preset[@"superScreen"] boolValue]?NSControlStateValueOn:NSControlStateValueOff;
        [mainController.fps selectItemAtIndex:1];[mainController.bitrate selectItemAtIndex:2];[mainController.codec selectItemAtIndex:0];
        if(preset){
            NSString* fps=[NSString stringWithFormat:@"%u",[preset[@"fps"] unsignedIntValue]];
            NSString* bitrate=[NSString stringWithFormat:@"%u",[preset[@"bitrate"] unsignedIntValue]/1000000];
            if([mainController.fps itemWithTitle:fps])[mainController.fps selectItemWithTitle:fps];
            if([mainController.bitrate itemWithTitle:bitrate])[mainController.bitrate selectItemWithTitle:bitrate];
            NSInteger index=[preset[@"codec"] integerValue]+1;
            if(index>=1&&index<mainController.codec.numberOfItems&&[mainController.codec itemAtIndex:index].enabled)[mainController.codec selectItemAtIndex:index];
        }
        [mainController updateEnabled];
        if([d[@"quick"] boolValue]&&mainController.desktopButton.enabled){
            if([d[@"resuming"] boolValue]&&!exact)mainController.status.stringValue=@"原显示器已不可用，请手动选择后开启远程桌面。";
            else [mainController desktop:nil];
        }
    });
}
void nr_mac_ui_file_state(int32_t role,int32_t phase,int32_t active,double percent,
    const char* name,const char* message,const char* amount){
    NSString* n=str(name),*m=str(message),*a=str(amount);
    dispatch_async(dispatch_get_main_queue(),^{
        if(!mainController||role<0||role>1)return;
        auto panel=filePanel(role);BOOL was=panel.active;panel.active=active!=0;
        if(panel.active&&!was)[panel show];
        panel.fileName.stringValue=n.length?n:@"文件传输";panel.fileName.toolTip=n;
        panel.status.stringValue=m;panel.amount.stringValue=a;
        panel.progress.indeterminate=phase==0;
        if(phase==0)[panel.progress startAnimation:nil];
        else{[panel.progress stopAnimation:nil];panel.progress.doubleValue=std::clamp(percent,0.0,100.0);}
        panel.cancel.title=panel.active?@"取消传输":@"关闭";
        panel.cancel.bezelColor=panel.active?rgb(0xba4053):accent();panel.cancel.enabled=YES;
        if(role==1){mainController.fileBusy=panel.active;[mainController updateEnabled];}
    });
}
void nr_mac_ui_file_pick(int64_t id,int32_t role,int32_t save,const char* title,const char* message,const char* suggested){
    NSString* t=str(title),*m=str(message),*n=str(suggested);
    dispatch_async(dispatch_get_main_queue(),^{
        if(!mainController||role<0||role>1)return;
        auto panel=filePanel(role);
        if(panel.picker){if(mainController.callback)mainController.callback(14,"",id,0);return;}
        NSSavePanel* picker;
        if(save){picker=[NSSavePanel savePanel];picker.nameFieldStringValue=n?:@"";picker.canCreateDirectories=YES;}
        else{
            NSOpenPanel* open=[NSOpenPanel openPanel];open.canChooseFiles=YES;open.canChooseDirectories=NO;
            open.allowsMultipleSelection=NO;open.resolvesAliases=NO;picker=open;
        }
        picker.treatsFilePackagesAsDirectories=YES;
        picker.title=t;picker.message=m;picker.prompt=save?@"接收并保存":@"发送所选文件";
        panel.picker=picker;panel.pickerId=id;[panel show];
        [picker beginSheetModalForWindow:panel.window completionHandler:^(NSModalResponse result){
            if(panel.pickerId==id){panel.picker=nil;panel.pickerId=0;}
            NSString* path=result==NSModalResponseOK&&picker.URL.isFileURL?picker.URL.path:nil;
            if(mainController.callback)mainController.callback(14,path?path.UTF8String:"",id,path!=nil);
        }];
    });
}
void nr_mac_ui_file_cancel_pick(int64_t id){
    dispatch_async(dispatch_get_main_queue(),^{
        for(int i=0;i<2;++i){auto panel=filePanels[i];
            if(panel.picker&&panel.pickerId==id)[panel.window endSheet:panel.picker returnCode:NSModalResponseCancel];
        }
    });
}
void nr_mac_ui_approve(int64_t id,const char* title,const char* message,const char* allow,int32_t persistent){
    NSString* t=str(title),*m=str(message),*a=str(allow);
    dispatch_async(dispatch_get_main_queue(),^{
        if(!mainController||mainController.approval){if(mainController.callback)mainController.callback(8,"",id,0);return;}
        NSAlert* alert=[NSAlert new];alert.messageText=t;alert.informativeText=m;
        [alert addButtonWithTitle:a];[alert addButtonWithTitle:@"拒绝"];
        if(persistent)[alert addButtonWithTitle:@"始终允许远控"];
        alert.buttons[0].keyEquivalent=@"";alert.buttons[1].keyEquivalent=@"\r";
        if(persistent)alert.buttons[2].keyEquivalent=@"";
        [mainController showMain:nil];
        mainController.approval=alert;mainController.approvalId=id;
        [alert beginSheetModalForWindow:mainController.window completionHandler:^(NSModalResponse response){
            if(mainController.approvalId==id){mainController.approval=nil;mainController.approvalId=0;}
            if(mainController.callback)mainController.callback(8,"",id,response==NSAlertFirstButtonReturn?1:persistent&&response==NSAlertThirdButtonReturn?2:0);
        }];
    });
}
void nr_mac_ui_edit_access(int64_t id,const char* name,const char* options){
    NSString* n=str(name),*s=str(options);
    dispatch_async(dispatch_get_main_queue(),^{
        if(!mainController||mainController.approval){if(mainController.callback)mainController.callback(8,"",id,0);return;}
        NSArray* values=parse(s);if(![values isKindOfClass:NSArray.class]||values.count>16){mainController.callback(8,"",id,0);return;}
        NSAlert* alert=[NSAlert new];alert.messageText=[NSString stringWithFormat:@"管理 %@ 的长期授权",n];
        alert.informativeText=@"这些权限绑定此设备证书。减少权限会终止当前被控会话。文件仍逐项确认。";
        NSMutableArray<NSButton*>* boxes=[NSMutableArray array];
        auto accessory=[[NSView alloc]initWithFrame:NSMakeRect(0,0,400,24*values.count)];
        for(NSUInteger i=0;i<values.count;++i){
            NSDictionary* value=values[i];
            auto box=[NSButton checkboxWithTitle:value[@"label"] target:nil action:nil];
            box.tag=[value[@"bit"] integerValue];box.state=[value[@"enabled"] boolValue]?NSControlStateValueOn:NSControlStateValueOff;
            box.frame=NSMakeRect(0,24*(values.count-i-1),400,24);[accessory addSubview:box];[boxes addObject:box];
        }
        alert.accessoryView=accessory;[alert addButtonWithTitle:@"保存授权"];[alert addButtonWithTitle:@"取消"];
        [mainController showMain:nil];mainController.approval=alert;mainController.approvalId=id;
        [alert beginSheetModalForWindow:mainController.window completionHandler:^(NSModalResponse response){
            int64_t access=0;
            if(response==NSAlertFirstButtonReturn){for(NSButton* box in boxes)if(box.state==NSControlStateValueOn)access|=box.tag;++access;}
            if(mainController.approvalId==id){mainController.approval=nil;mainController.approvalId=0;}
            if(mainController.callback)mainController.callback(8,"",id,access);
        }];
    });
}
void nr_mac_ui_cancel_approval(int64_t id){
    dispatch_async(dispatch_get_main_queue(),^{if(mainController.approval&&mainController.approvalId==id)
        [mainController.window endSheet:mainController.approval.window returnCode:NSModalResponseCancel];});
}
void nr_mac_ui_quit(void){dispatch_async(dispatch_get_main_queue(),^{
    for(int i=0;i<2;++i){auto panel=filePanels[i];if(panel.picker)[panel.window endSheet:panel.picker returnCode:NSModalResponseCancel];[panel.window orderOut:nil];filePanels[i]=nil;}
    [mainController.window orderOut:nil];[NSApp stop:nil];
    NSEvent* event=[NSEvent otherEventWithType:NSEventTypeApplicationDefined location:NSZeroPoint modifierFlags:0 timestamp:0
        windowNumber:0 context:nil subtype:0 data1:0 data2:0];[NSApp postEvent:event atStart:YES];
});}
