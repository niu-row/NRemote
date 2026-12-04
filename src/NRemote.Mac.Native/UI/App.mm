#import <AppKit/AppKit.h>
#import <QuartzCore/QuartzCore.h>
#import <Metal/Metal.h>
#import <ServiceManagement/ServiceManagement.h>
#include "VideoView.h"
#include "../Platform/Display.h"
#include "../Input/KeyMap.h"
#include <algorithm>
#include <cmath>
#include <cstring>
#include <CoreGraphics/CGSession.h>
#include <memory>
#include <array>
#include <IOKit/hidsystem/IOLLEvent.h>

namespace {
NSString* str(const char* s){return s?[NSString stringWithUTF8String:s]:@"";}
NSString* json(id obj){
    NSData* data=[NSJSONSerialization dataWithJSONObject:obj options:0 error:nil];
    return data?[[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding]:@"{}";
}
id parse(NSString* s){return [NSJSONSerialization JSONObjectWithData:[s dataUsingEncoding:NSUTF8StringEncoding] options:0 error:nil];}
void main_sync(dispatch_block_t block){if(NSThread.isMainThread)block();else dispatch_sync(dispatch_get_main_queue(),block);}
bool hdr_screen(NSScreen* screen){
    return screen&&screen.maximumPotentialExtendedDynamicRangeColorComponentValue>1.0;
}
NSTextField* label(NSString* text){
    NSTextField* field=[NSTextField labelWithString:text];
    field.lineBreakMode=NSLineBreakByWordWrapping;field.maximumNumberOfLines=0;return field;
}
NSButton* button(NSString* title,id target,SEL action){
    NSButton* b=[NSButton buttonWithTitle:title target:target action:action];b.bezelStyle=NSBezelStyleRounded;return b;
}
NSColor* rgb(uint32_t value){return [NSColor colorWithSRGBRed:((value>>16)&255)/255.0 green:((value>>8)&255)/255.0 blue:(value&255)/255.0 alpha:1];}
NSColor* accent(){return rgb(0x4161e8);}
NSTextField* caption(NSString* value){auto f=label(value);f.font=[NSFont systemFontOfSize:12];f.textColor=rgb(0x64748b);return f;}
NSTextField* heading(NSString* value,CGFloat size=16){auto f=label(value);f.font=[NSFont systemFontOfSize:size weight:NSFontWeightSemibold];f.textColor=rgb(0x172238);return f;}
NSView* painted(uint32_t color,CGFloat radius=0,bool border=false){
    NSView* view=[NSView new];view.wantsLayer=YES;view.layer.backgroundColor=rgb(color).CGColor;
    view.layer.cornerRadius=radius;if(border){view.layer.borderWidth=1;view.layer.borderColor=rgb(0xdfe5ef).CGColor;}
    return view;
}
NSView* spacer(){auto v=[NSView new];[v setContentHuggingPriority:NSLayoutPriorityDefaultLow forOrientation:NSLayoutConstraintOrientationHorizontal];return v;}
NSImageView* symbol(NSString* name,NSColor* color,CGFloat size){
    auto image=[NSImage imageWithSystemSymbolName:name accessibilityDescription:nil]?:[NSImage imageWithSystemSymbolName:@"desktopcomputer" accessibilityDescription:nil];
    auto config=[NSImageSymbolConfiguration configurationWithPointSize:size weight:NSFontWeightMedium];
    NSImageView* v=[NSImageView imageViewWithImage:[image imageWithSymbolConfiguration:config]?:image];
    v.contentTintColor=color;[v.widthAnchor constraintEqualToConstant:size+4].active=YES;
    [v.heightAnchor constraintEqualToConstant:size+4].active=YES;return v;
}
NSButton* primary(NSString* title,id target,SEL action){
    auto b=button(title,target,action);b.bezelColor=accent();b.controlSize=NSControlSizeLarge;
    [b.heightAnchor constraintGreaterThanOrEqualToConstant:34].active=YES;return b;
}
NSButton* navButton(NSString* title,NSString* imageName,NSInteger tag,id target,SEL action){
    auto b=[NSButton buttonWithTitle:title target:target action:action];b.bordered=NO;
    b.tag=tag;b.alignment=NSTextAlignmentLeft;b.imagePosition=NSImageLeft;
    b.image=[NSImage imageWithSystemSymbolName:imageName accessibilityDescription:nil];
    b.contentTintColor=rgb(0xaebbd0);b.font=[NSFont systemFontOfSize:13 weight:NSFontWeightMedium];
    b.wantsLayer=YES;b.layer.cornerRadius=8;
    [b.heightAnchor constraintEqualToConstant:36].active=YES;
    [b setAccessibilityLabel:title];return b;
}
NSStackView* row(NSArray<NSView*>* views){
    auto s=[NSStackView stackViewWithViews:views];s.orientation=NSUserInterfaceLayoutOrientationHorizontal;
    s.spacing=8;s.alignment=NSLayoutAttributeCenterY;return s;
}
NSStackView* column(NSArray<NSView*>* views){
    auto s=[NSStackView stackViewWithViews:views];s.orientation=NSUserInterfaceLayoutOrientationVertical;
    s.spacing=12;s.alignment=NSLayoutAttributeLeading;return s;
}
void fill(NSView* parent,NSView* child,CGFloat margin){
    child.translatesAutoresizingMaskIntoConstraints=NO;[parent addSubview:child];
    [NSLayoutConstraint activateConstraints:@[
        [child.leadingAnchor constraintEqualToAnchor:parent.leadingAnchor constant:margin],
        [child.trailingAnchor constraintEqualToAnchor:parent.trailingAnchor constant:-margin],
        [child.topAnchor constraintEqualToAnchor:parent.topAnchor constant:margin],
        [child.bottomAnchor constraintEqualToAnchor:parent.bottomAnchor constant:-margin]]];
}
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
@property(nonatomic,strong) NSMenuItem* lowLatencyItem;
@property(nonatomic,weak) CAMetalLayer* activeVideoLayer;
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
    _activeVideoLayer.displaySyncEnabled=!enabled;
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
    auto brandIcon=painted(0x4161e8,12);[brandIcon.widthAnchor constraintEqualToConstant:42].active=YES;
    [brandIcon.heightAnchor constraintEqualToConstant:42].active=YES;
    auto icon=symbol(@"rectangle.on.rectangle",NSColor.whiteColor,22);
    icon.translatesAutoresizingMaskIntoConstraints=NO;[brandIcon addSubview:icon];
    [NSLayoutConstraint activateConstraints:@[[icon.centerXAnchor constraintEqualToAnchor:brandIcon.centerXAnchor],[icon.centerYAnchor constraintEqualToAnchor:brandIcon.centerYAnchor]]];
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
    _hostState=caption(@"被控服务未启用");_hostState.textColor=NSColor.whiteColor;
    _hostDot=painted(0x93a0b3,4);[_hostDot.widthAnchor constraintEqualToConstant:8].active=YES;[_hostDot.heightAnchor constraintEqualToConstant:8].active=YES;
    _hostButton=primary(@"启用局域网被控",self,@selector(toggleHost:));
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
    [self emit:1 text:@"" a:0 b:0];
}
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
    BOOL enabled=[self selectedTrusted]!=nil;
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
    _selectedConnect.enabled=!_hasPeer&&!_connecting&&selected>=0;
    if(![manual isEqualToString:previous[@"address"]])_ip.stringValue=manual;
}
-(void)updateEnabled{
    _connectButton.enabled=!_hasPeer&&!_connecting;_ip.enabled=!_hasPeer&&!_connecting;
    _devices.enabled=!_connecting;
    _cancelConnect.hidden=!_connecting;_connectButton.title=_connecting?@"连接中…":@"连接";
    _disconnectButton.enabled=_hasPeer;_fileMenu.enabled=_hasPeer&&_fileSupported&&!_fileBusy;
    _desktopButton.enabled=_hasPeer&&_hasStream&&_displays.numberOfItems>0&&!_viewerActive;
    _desktopButton.title=_viewerActive?@"远程桌面进行中":@"开始远程桌面";
    _selectedConnect.enabled=!_hasPeer&&!_connecting&&[self selectedDevice]!=nil;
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
-(void)toggleHost:(id)sender{[self emit:2 text:@"" a:!_hostRunning b:0];}
-(void)scan:(id)sender{[self emit:3 text:@"" a:0 b:0];}
-(void)screenPermission:(id)sender{nr_mac_request_permission(1);}
-(void)inputPermission:(id)sender{nr_mac_request_permission(2);}
-(void)selectDevice:(id)sender{
    NSDictionary* selected=[self selectedDevice];
    _selectedConnect.enabled=!_hasPeer&&!_connecting&&selected!=nil;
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
    if(_hasPeer||_connecting)return;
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


// This visual indicator never intercepts pointer events.
@interface NRRemotePointer : NSImageView
@end
@implementation NRRemotePointer
-(NSView*)hitTest:(NSPoint)point{return nil;}
@end

@interface NRSurface : NSView
@property(nonatomic) NrMacVideoView* owner;
@property(nonatomic) BOOL pan;
-(void)refreshPointer;
-(void)cursorState:(BOOL)enabled visible:(BOOL)visible onDisplay:(BOOL)onDisplay x:(int32_t)x y:(int32_t)y
    shape:(uint64_t)shape width:(uint32_t)width height:(uint32_t)height hotspotX:(uint32_t)hx hotspotY:(uint32_t)hy
    rgba:(const uint8_t*)rgba length:(uint32_t)length;
@end
@implementation NRSurface {
    std::array<bool,128> _modifiers;
    NSPoint _last;
    BOOL _dragging;
    BOOL _separatePointer,_remoteVisible,_remoteOnDisplay;
    int32_t _remoteX,_remoteY;
    uint64_t _remoteShape;
    uint32_t _shapeWidth,_shapeHeight,_hotspotX,_hotspotY;
    NSBitmapImageRep* _pointerBitmap;
    NSCursor* _remoteCursor;
    NSCursor* _appliedCursor;
    NRRemotePointer* _pointerIndicator;
    NSSize _cursorSize;
}
-(BOOL)isFlipped{return YES;}
-(BOOL)acceptsFirstResponder{return YES;}
-(BOOL)acceptsFirstMouse:(NSEvent*)event{return YES;}
-(void)updateTrackingAreas{
    [super updateTrackingAreas];
    for(NSTrackingArea* a in self.trackingAreas)[self removeTrackingArea:a];
    [self addTrackingArea:[[NSTrackingArea alloc]initWithRect:NSZeroRect
        options:NSTrackingMouseMoved|NSTrackingMouseEnteredAndExited|NSTrackingCursorUpdate|NSTrackingActiveInKeyWindow|NSTrackingInVisibleRect owner:self userInfo:nil]];
}
-(void)layout{[super layout];[self updatePixels];}
-(void)viewDidMoveToWindow{[super viewDidMoveToWindow];[self updatePixels];}
-(void)viewDidChangeBackingProperties{[super viewDidChangeBackingProperties];[self updatePixels];}
-(void)updatePixels{
    if(!_owner)return;
    NSRect px=[self convertRectToBacking:self.bounds];
    uint32_t w=uint32_t(std::max(0.0,std::round(px.size.width))),h=uint32_t(std::max(0.0,std::round(px.size.height)));
    const bool changed=_owner->width!=w||_owner->height!=h;
    if(changed){_owner->presentation->Invalidate();[self releaseInput];}
    _owner->layer.frame=self.bounds;_owner->layer.contentsScale=self.window.backingScaleFactor?:1;
    if(w&&h)_owner->layer.drawableSize=CGSizeMake(w,h);
    _owner->width=w;_owner->height=h;
    if(changed)_owner->callback(7,0,0,0,0,nullptr);
}
-(NSPoint)pixel:(NSEvent*)e{
    NSPoint p=[self convertPoint:e.locationInWindow fromView:nil];NSRect b=self.bounds;
    if(!_owner||b.size.width<=0||b.size.height<=0)return NSMakePoint(-1,-1);
    // Map from the actual surface bounds to its drawable's physical pixels.
    // In particular, neither the window origin nor a Retina backing origin
    // is an offset within the rendered texture.
    return NSMakePoint((p.x-NSMinX(b))*double(_owner->width.load())/NSWidth(b),
                       (p.y-NSMinY(b))*double(_owner->height.load())/NSHeight(b));
}
-(void)restoreLocalCursor{
    if(_appliedCursor){
        _appliedCursor=nil;
        // Do not set a global cursor while another application is active.
        if(NSApp.active&&self.window.keyWindow)[NSCursor.arrowCursor set];
    }
}
-(void)refreshPointer{
    if(!_owner||!_separatePointer){
        [self restoreLocalCursor];_pointerIndicator.hidden=YES;return;
    }
    NrMacViewport r{};
    if(!_owner->presentation->Displayed(r)||r.width!=_owner->width||r.height!=_owner->height||
        r.source_right<=r.source_left||r.source_bottom<=r.source_top||r.dest_right<=r.dest_left||r.dest_bottom<=r.dest_top){
        [self restoreLocalCursor];_pointerIndicator.hidden=YES;return;
    }
    const NSRect bounds=self.bounds;
    if(!r.width||!r.height||NSWidth(bounds)<=0||NSHeight(bounds)<=0)return;
    const double px=NSWidth(bounds)/r.width,py=NSHeight(bounds)/r.height;
    const double sx=px*(r.dest_right-r.dest_left)/double(r.source_right-r.source_left);
    const double sy=py*(r.dest_bottom-r.dest_top)/double(r.source_bottom-r.source_top);
    NSCursor* cursor=NSCursor.arrowCursor;
    NSPoint hotspot=cursor.hotSpot;
    if(_pointerBitmap&&_remoteShape){
        NSSize size=NSMakeSize(std::clamp(_shapeWidth*sx,1.0,128.0),std::clamp(_shapeHeight*sy,1.0,128.0));
        if(!_remoteCursor||!NSEqualSizes(_cursorSize,size)){
            NSImage* image=[[NSImage alloc]initWithSize:size];
            _pointerBitmap.size=size;[image addRepresentation:_pointerBitmap];
            _remoteCursor=[[NSCursor alloc]initWithImage:image hotSpot:NSMakePoint(_hotspotX*size.width/_shapeWidth,_hotspotY*size.height/_shapeHeight)];
            _cursorSize=size;
        }
        cursor=_remoteCursor;hotspot=cursor.hotSpot;
    }
    NSPoint local=[self convertPoint:self.window.mouseLocationOutsideOfEventStream fromView:nil];
    NSPoint inContent=[self.window.contentView.superview convertPoint:self.window.mouseLocationOutsideOfEventStream fromView:nil];
    NSView* hit=[self.window.contentView hitTest:inContent];
    bool over=NSApp.active&&self.window.keyWindow&&_owner->input&&!_pan&&hit==self&&
        NSPointInRect(local,NSMakeRect(NSMinX(bounds)+r.dest_left*px,NSMinY(bounds)+r.dest_top*py,
                                      (r.dest_right-r.dest_left)*px,(r.dest_bottom-r.dest_top)*py));
    if(over){
        if(!_remoteVisible&&_remoteOnDisplay){
            static NSCursor* blank;
            if(!blank)blank=[[NSCursor alloc]initWithImage:[[NSImage alloc]initWithSize:NSMakeSize(1,1)] hotSpot:NSZeroPoint];
            cursor=blank;
        }
        // AppKit's hardware cursor is the prediction: it moves immediately,
        // at the exact local event hotspot, with the remote Windows shape.
        [cursor set];_appliedCursor=cursor;_pointerIndicator.hidden=YES;return;
    }
    [self restoreLocalCursor];
    bool show=_remoteVisible&&_remoteOnDisplay&&_remoteX>=r.source_left&&_remoteX<r.source_right&&
        _remoteY>=r.source_top&&_remoteY<r.source_bottom;
    if(!show){_pointerIndicator.hidden=YES;return;}
    if(!_pointerIndicator){
        _pointerIndicator=[[NRRemotePointer alloc]initWithFrame:NSZeroRect];
        _pointerIndicator.imageScaling=NSImageScaleAxesIndependently;
        [self addSubview:_pointerIndicator positioned:NSWindowAbove relativeTo:nil];
    }
    NSImage* image=cursor.image;
    _pointerIndicator.image=image;
    _pointerIndicator.frame=NSMakeRect(NSMinX(bounds)+r.dest_left*px+(_remoteX-r.source_left)*sx-hotspot.x,
        NSMinY(bounds)+r.dest_top*py+(_remoteY-r.source_top)*sy-hotspot.y,image.size.width,image.size.height);
    _pointerIndicator.hidden=NO;
}
-(void)cursorState:(BOOL)enabled visible:(BOOL)visible onDisplay:(BOOL)onDisplay x:(int32_t)x y:(int32_t)y
    shape:(uint64_t)shape width:(uint32_t)width height:(uint32_t)height hotspotX:(uint32_t)hx hotspotY:(uint32_t)hy
    rgba:(const uint8_t*)rgba length:(uint32_t)length{
    _separatePointer=enabled;_remoteVisible=visible;_remoteOnDisplay=onDisplay;_remoteX=x;_remoteY=y;
    if(!enabled||!shape){
        _remoteShape=0;_pointerBitmap=nil;_remoteCursor=nil;
    }else if(shape!=_remoteShape&&rgba&&width&&height&&width<=128&&height<=128&&hx<width&&hy<height&&length==width*height*4){
        auto bitmap=[[NSBitmapImageRep alloc]initWithBitmapDataPlanes:nullptr pixelsWide:width pixelsHigh:height
            bitsPerSample:8 samplesPerPixel:4 hasAlpha:YES isPlanar:NO colorSpaceName:NSCalibratedRGBColorSpace
            bitmapFormat:NSBitmapFormatAlphaNonpremultiplied bytesPerRow:width*4 bitsPerPixel:32];
        if(bitmap&&bitmap.bitmapData){
            memcpy(bitmap.bitmapData,rgba,length);
            _pointerBitmap=bitmap;_remoteCursor=nil;_remoteShape=shape;_shapeWidth=width;_shapeHeight=height;_hotspotX=hx;_hotspotY=hy;
        }
    }
    [self refreshPointer];
}
-(void)mouseEntered:(NSEvent*)e{[self refreshPointer];}
-(void)mouseExited:(NSEvent*)e{[self restoreLocalCursor];[self refreshPointer];}
-(void)cursorUpdate:(NSEvent*)e{if(_separatePointer)[self refreshPointer];else [super cursorUpdate:e];}
-(void)emit:(int)kind event:(NSEvent*)e code:(uint32_t)code value:(int32_t)value{
    if(!_owner)return;
    auto p=[self pixel:e];
    const int32_t x=int32_t(std::floor(p.x)),y=int32_t(std::floor(p.y));
    NrMacViewport raster{};
    const bool valid=_owner->presentation->Displayed(raster)&&raster.width==_owner->width&&raster.height==_owner->height;
    const bool inside=valid&&x>=raster.dest_left&&x<raster.dest_right&&y>=raster.dest_top&&y<raster.dest_bottom;
    // Separate cursor uses the current local hotspot, not the delayed video.
    if(!inside&&!(kind==2&&value==0))return;
    _owner->callback(kind,x,y,code,value,valid?&raster:nullptr);
}
-(BOOL)eventOverSurface:(NSEvent*)e{
    auto content=self.window.contentView;
    if(!content)return NO;
    auto p=[content.superview convertPoint:e.locationInWindow fromView:nil];
    return [content hitTest:p]==self;
}
-(void)mouseMoved:(NSEvent*)e{
    [self refreshPointer];
    if(_owner&&_owner->input&&!_pan&&[self eventOverSurface:e])[self emit:1 event:e code:0 value:0];
}
-(void)mouseDown:(NSEvent*)e{
    [self.window makeFirstResponder:self];
    if(_pan){_dragging=YES;_last=[self pixel:e];return;}
    if(_owner&&_owner->input)[self emit:2 event:e code:1 value:1];
}
-(void)mouseUp:(NSEvent*)e{
    if(_pan){_dragging=NO;return;}
    if(_owner&&_owner->input)[self emit:2 event:e code:1 value:0];
}
-(void)mouseDragged:(NSEvent*)e{
    if(_pan&&_dragging){auto p=[self pixel:e];_owner->presentation->Invalidate();_owner->callback(10,int32_t(p.x-_last.x),int32_t(p.y-_last.y),0,0,nullptr);_last=p;}
    else if(_owner&&_owner->input&&!_pan)[self emit:1 event:e code:0 value:0];
}
-(void)rightMouseDown:(NSEvent*)e{[self.window makeFirstResponder:self];if(_owner&&_owner->input&&!_pan)[self emit:2 event:e code:2 value:1];}
-(void)rightMouseUp:(NSEvent*)e{if(_owner&&_owner->input&&!_pan)[self emit:2 event:e code:2 value:0];}
-(void)rightMouseDragged:(NSEvent*)e{if(_owner&&_owner->input&&!_pan)[self emit:1 event:e code:0 value:0];}
-(void)otherMouseDown:(NSEvent*)e{if(_owner&&_owner->input&&!_pan&&e.buttonNumber<5)[self emit:2 event:e code:uint32_t(e.buttonNumber+1) value:1];}
-(void)otherMouseUp:(NSEvent*)e{if(_owner&&_owner->input&&!_pan&&e.buttonNumber<5)[self emit:2 event:e code:uint32_t(e.buttonNumber+1) value:0];}
-(void)otherMouseDragged:(NSEvent*)e{if(_owner&&_owner->input&&!_pan)[self emit:1 event:e code:0 value:0];}
-(void)scrollWheel:(NSEvent*)e{
    if(_owner&&_owner->input&&!_pan&&[self eventOverSurface:e]){
        auto delta=int32_t(std::clamp(std::round(e.scrollingDeltaY*(e.hasPreciseScrollingDeltas?12:120)),-1200.0,1200.0));
        if(delta)[self emit:3 event:e code:0 value:delta];
    }
}
-(void)keyDown:(NSEvent*)e{if(_owner&&_owner->input&&!_pan)if(auto code=nr::ToScan(e.keyCode))_owner->callback(4,0,0,*code,1,nullptr);}
-(void)keyUp:(NSEvent*)e{if(_owner&&_owner->input&&!_pan)if(auto code=nr::ToScan(e.keyCode))_owner->callback(4,0,0,*code,0,nullptr);}
-(void)flagsChanged:(NSEvent*)e{
    if(!_owner||!_owner->input||_pan||e.keyCode>=_modifiers.size())return;
    auto code=nr::ToScan(e.keyCode);if(!code)return;
    if(e.keyCode==57){_owner->callback(4,0,0,*code,1,nullptr);_owner->callback(4,0,0,*code,0,nullptr);return;}
    // A focus change clears forwarded state, but does not physically release
    // the user's keyboard. Read the actual left/right modifier state rather
    // than treating the next flagsChanged event as an unconditional toggle.
    uint64_t side=0,group=0,aggregate=0;
    switch(e.keyCode){
        case 54:side=NX_DEVICERCMDKEYMASK;group=NX_DEVICELCMDKEYMASK|NX_DEVICERCMDKEYMASK;aggregate=NSEventModifierFlagCommand;break;
        case 55:side=NX_DEVICELCMDKEYMASK;group=NX_DEVICELCMDKEYMASK|NX_DEVICERCMDKEYMASK;aggregate=NSEventModifierFlagCommand;break;
        case 56:side=NX_DEVICELSHIFTKEYMASK;group=NX_DEVICELSHIFTKEYMASK|NX_DEVICERSHIFTKEYMASK;aggregate=NSEventModifierFlagShift;break;
        case 60:side=NX_DEVICERSHIFTKEYMASK;group=NX_DEVICELSHIFTKEYMASK|NX_DEVICERSHIFTKEYMASK;aggregate=NSEventModifierFlagShift;break;
        case 58:side=NX_DEVICELALTKEYMASK;group=NX_DEVICELALTKEYMASK|NX_DEVICERALTKEYMASK;aggregate=NSEventModifierFlagOption;break;
        case 61:side=NX_DEVICERALTKEYMASK;group=NX_DEVICELALTKEYMASK|NX_DEVICERALTKEYMASK;aggregate=NSEventModifierFlagOption;break;
        case 59:side=NX_DEVICELCTLKEYMASK;group=NX_DEVICELCTLKEYMASK|NX_DEVICERCTLKEYMASK;aggregate=NSEventModifierFlagControl;break;
        case 62:side=NX_DEVICERCTLKEYMASK;group=NX_DEVICELCTLKEYMASK|NX_DEVICERCTLKEYMASK;aggregate=NSEventModifierFlagControl;break;
        default:return;
    }
    uint64_t flags=e.modifierFlags;
    bool down=(flags&aggregate)!=0&&((flags&group)?(flags&side)!=0:
        CGEventSourceKeyState(kCGEventSourceStateCombinedSessionState,e.keyCode));
    if(down==_modifiers[e.keyCode])return;
    _modifiers[e.keyCode]=down;
    _owner->callback(4,0,0,*code,down,nullptr);
}
-(void)releaseInput{[self restoreLocalCursor];_pointerIndicator.hidden=YES;_modifiers.fill(false);_dragging=NO;if(_owner)_owner->callback(5,0,0,0,0,nullptr);}
-(BOOL)resignFirstResponder{[self releaseInput];return [super resignFirstResponder];}
@end
// A small local-only hit target. Dragging never sends remote input and a
// remote drag that started on the video remains owned by the video surface.
@interface NRFullscreenCapsule : NSButton
@property(nonatomic,copy) void (^beginInteraction)(void);
@property(nonatomic,copy) void (^moveBy)(CGFloat delta,BOOL finished);
@end
@implementation NRFullscreenCapsule {
    BOOL _tracking,_dragged;
    CGFloat _startX,_lastX;
}
-(BOOL)acceptsFirstMouse:(NSEvent*)event{return YES;}
-(BOOL)acceptsFirstResponder{return YES;}
-(void)resetCursorRects{[self addCursorRect:self.bounds cursor:NSCursor.pointingHandCursor];}
-(void)mouseDown:(NSEvent*)event{
    if(!self.enabled)return;
    _tracking=YES;_dragged=NO;_startX=_lastX=event.locationInWindow.x;
    if(_beginInteraction)_beginInteraction();
    self.highlighted=YES;
}
-(void)mouseDragged:(NSEvent*)event{
    if(!_tracking)return;
    CGFloat x=event.locationInWindow.x;
    if(!_dragged&&std::abs(x-_startX)<4)return;
    _dragged=YES;
    if(_moveBy)_moveBy(x-_lastX,NO);
    _lastX=x;
}
-(void)mouseUp:(NSEvent*)event{
    if(!_tracking)return;
    _tracking=NO;self.highlighted=NO;
    if(_dragged){if(_moveBy)_moveBy(0,YES);}
    else if(NSPointInRect([self convertPoint:event.locationInWindow fromView:nil],self.bounds))[self performClick:nil];
    else if(_moveBy)_moveBy(0,YES);
}
@end

@interface NRVideoDelegate : NSObject<NSWindowDelegate>
@property(nonatomic) NrMacVideoView* owner;
@property(nonatomic,strong) NRSurface* surface;
@property(nonatomic,strong) NSPopUpButton* mode;
@property(nonatomic,strong) NSSlider* zoom;
@property(nonatomic,strong) NSStackView* zoomGroup;
@property(nonatomic,strong) NSTextField* zoomValue;
@property(nonatomic,strong) NSButton* full;
@property(nonatomic,strong) NSPopUpButton* clipboardMenu;
@property(nonatomic,strong) NSPopUpButton* systemScaleMenu;
@property(nonatomic) uint32_t scaleGeneration;
@property(nonatomic,strong) NSButton* audioMute;
@property(nonatomic,strong) NSButton* control;
@property(nonatomic) BOOL controlPreference;
@property(nonatomic,strong) NSView* toolbarBar;
@property(nonatomic,strong) NSTextField* statusLabel;
@property(nonatomic,strong) NSArray<NSLayoutConstraint*>* normalLayout;
@property(nonatomic,strong) NSArray<NSLayoutConstraint*>* fullscreenLayout;
@property(nonatomic,strong) NSStackView* toolbar;
@property(nonatomic,strong) NSView* toolbarSpacer;
@property(nonatomic,strong) NSTextField* panelHeading;
@property(nonatomic,strong) NSTextField* panelStatus;
@property(nonatomic,strong) NRFullscreenCapsule* capsule;
@property(nonatomic,strong) NSArray<NSLayoutConstraint*>* normalBarLayout;
@property(nonatomic,strong) NSArray<NSLayoutConstraint*>* panelBarLayout;
@property(nonatomic,strong) NSLayoutConstraint* panelCenter;
@property(nonatomic,strong) NSLayoutConstraint* panelTop;
@property(nonatomic,strong) NSLayoutConstraint* panelWidth;
@property(nonatomic,strong) id panelMonitor;
@property(nonatomic) CGFloat capsulePosition;
@property(nonatomic) BOOL immersive;
@property(nonatomic) BOOL presentationOwned;
@property(nonatomic) BOOL fullscreenTransition;
-(void)releaseFullscreenPresentation;
-(void)closeImmersivePanel:(BOOL)restoreFocus;
-(void)layoutImmersiveChrome;
@end
@implementation NRVideoDelegate
-(NSApplicationPresentationOptions)window:(NSWindow*)window willUseFullScreenPresentationOptions:(NSApplicationPresentationOptions)options{
    // Native fullscreen Space. Hide, rather than auto-hide: reaching any
    // screen edge must remain a remote operation. No kiosk restrictions.
    return NSApplicationPresentationFullScreen|NSApplicationPresentationHideMenuBar|NSApplicationPresentationHideDock;
}
-(void)applyFullscreenPresentation{
    if(!_owner||!_immersive||_fullscreenTransition||!NSApp.active||!_owner->window.keyWindow||
        !(_owner->window.styleMask&NSWindowStyleMaskFullScreen))return;
    // AppKit can finish the Space transition with only FullScreen active.
    // Explicitly apply the policy to this application after the transition.
    const auto desired=NSApplicationPresentationHideMenuBar|NSApplicationPresentationHideDock;
    NSApp.presentationOptions=desired;
    _presentationOwned=YES;
}
-(void)releaseFullscreenPresentation{
    if(!_presentationOwned)return;
    _presentationOwned=NO;
    // AppKit owns the native fullscreen state. Release only the
    // application-scoped presentation request, even during transitions.
    NSApp.presentationOptions=NSApplicationPresentationDefault;
}
-(void)layoutImmersiveChrome{
    if(!_owner||!_immersive)return;
    NSWindow* window=_owner->window;NSView* content=window.contentView;
    NSRect bounds=content.bounds;
    const CGFloat margin=6,width=56,height=18;
    // A camera housing may occupy the middle of a fullscreen display.
    CGFloat inset=0;
    if(window.screen){
        NSRect screenContent=[window convertRectToScreen:[content convertRect:bounds toView:nil]];
        inset=std::max(CGFloat(0),NSMaxY(screenContent)-(NSMaxY(window.screen.frame)-window.screen.safeAreaInsets.top));
    }
    CGFloat available=std::max(CGFloat(0),NSWidth(bounds)-width-2*margin);
    CGFloat left=NSMinX(bounds)+margin+available*_capsulePosition;
    _capsule.frame=NSMakeRect(left,NSMaxY(bounds)-inset-margin-height,width,height);
    CGFloat panelWidth=std::min(CGFloat(340),std::max(CGFloat(1),NSWidth(bounds)-2*margin));
    _panelWidth.constant=panelWidth;
    // Keep the expanded panel entirely within the display even when the
    // capsule has been moved near an edge.
    CGFloat center=std::clamp(NSMidX(_capsule.frame),NSMinX(bounds)+margin+panelWidth/2,
        std::max(NSMinX(bounds)+margin+panelWidth/2,NSMaxX(bounds)-margin-panelWidth/2));
    _panelCenter.constant=center-NSMinX(bounds);
    _panelTop.constant=inset+margin+height+6;
    [window invalidateCursorRectsForView:_capsule];
}
-(void)closeImmersivePanel:(BOOL)restoreFocus{
    if(_panelMonitor){[NSEvent removeMonitor:_panelMonitor];_panelMonitor=nil;}
    if(!_immersive)return;
    _toolbarBar.hidden=YES;
    _capsule.image=[NSImage imageWithSystemSymbolName:@"chevron.down" accessibilityDescription:nil];
    [_capsule setAccessibilityLabel:@"展开远控菜单"];
    if(restoreFocus&&_owner&&_owner->window.keyWindow)[_owner->window makeFirstResponder:_surface];
    [_surface refreshPointer];
}
-(void)toggleImmersivePanel:(id)sender{
    if(!_owner||!_immersive)return;
    if(!_toolbarBar.hidden){[self closeImmersivePanel:YES];return;}
    [_surface releaseInput];
    [_owner->window makeFirstResponder:_capsule];
    _toolbarBar.hidden=NO;
    _capsule.image=[NSImage imageWithSystemSymbolName:@"chevron.up" accessibilityDescription:nil];
    [_capsule setAccessibilityLabel:@"收起远控菜单"];
    [self layoutImmersiveChrome];
    [_owner->window.contentView layoutSubtreeIfNeeded];
    __weak NRVideoDelegate* weakSelf=self;
    _panelMonitor=[NSEvent addLocalMonitorForEventsMatchingMask:
        NSEventMaskLeftMouseDown|NSEventMaskRightMouseDown|NSEventMaskOtherMouseDown|NSEventMaskKeyDown
        handler:^NSEvent*(NSEvent* event){
            NRVideoDelegate* self=weakSelf;
            if(!self||!self.owner||event.window!=self.owner->window)return event;
            if(event.type==NSEventTypeKeyDown){
                if(event.keyCode==53){[self closeImmersivePanel:YES];return nil;}
                return event;
            }
            auto content=self.owner->window.contentView;
            NSPoint point=[content convertPoint:event.locationInWindow fromView:nil];
            if(!NSPointInRect(point,self.toolbarBar.frame)&&!NSPointInRect(point,self.capsule.frame))
                [self closeImmersivePanel:YES];
            return event; // An outside click still belongs to the remote surface.
        }];
}
-(void)moveCapsule:(CGFloat)delta finished:(BOOL)finished{
    if(!_owner||!_immersive)return;
    if(delta!=0){
        [self closeImmersivePanel:NO];
        CGFloat travel=NSWidth(_owner->window.contentView.bounds)-NSWidth(_capsule.frame)-12;
        if(travel>0)_capsulePosition=std::clamp(_capsulePosition+delta/travel,CGFloat(0),CGFloat(1));
        [self layoutImmersiveChrome];
        [_owner->window.contentView layoutSubtreeIfNeeded];
    }
    if(finished){
        [NSUserDefaults.standardUserDefaults setDouble:_capsulePosition forKey:@"FullscreenCapsulePosition"];
        [self closeImmersivePanel:YES];
    }
}
-(void)setImmersiveLayout:(BOOL)enabled{
    if(_immersive==enabled||!_owner)return;
    [_surface releaseInput];
    if(enabled){
        _immersive=YES;
        [NSLayoutConstraint deactivateConstraints:_normalLayout];
        [NSLayoutConstraint deactivateConstraints:_normalBarLayout];
        _toolbarBar.hidden=YES;_statusLabel.hidden=YES;
        _toolbar.orientation=NSUserInterfaceLayoutOrientationVertical;
        _toolbar.alignment=NSLayoutAttributeLeading;
        _toolbar.spacing=8;
        _toolbarSpacer.hidden=YES;_panelHeading.hidden=NO;_panelStatus.hidden=NO;
        _toolbarBar.layer.cornerRadius=12;_toolbarBar.layer.borderWidth=1;
        _toolbarBar.layer.borderColor=rgb(0xdfe5ef).CGColor;
        _capsule.hidden=NO;
        [self layoutImmersiveChrome];
        [NSLayoutConstraint activateConstraints:_panelBarLayout];
        [NSLayoutConstraint activateConstraints:_fullscreenLayout];
    }else{
        [self closeImmersivePanel:NO];
        _immersive=NO;_capsule.hidden=YES;
        [NSLayoutConstraint deactivateConstraints:_fullscreenLayout];
        [NSLayoutConstraint deactivateConstraints:_panelBarLayout];
        _toolbar.orientation=NSUserInterfaceLayoutOrientationHorizontal;
        _toolbar.alignment=NSLayoutAttributeCenterY;
        _toolbar.spacing=10;
        _toolbarSpacer.hidden=NO;_panelHeading.hidden=YES;_panelStatus.hidden=YES;
        _toolbarBar.layer.cornerRadius=0;_toolbarBar.layer.borderWidth=0;
        _toolbarBar.hidden=NO;_statusLabel.hidden=NO;
        [NSLayoutConstraint activateConstraints:_normalBarLayout];
        [NSLayoutConstraint activateConstraints:_normalLayout];
    }
    [_owner->window.contentView layoutSubtreeIfNeeded];
    [_surface updatePixels];
    if(_owner->window.keyWindow)[_owner->window makeFirstResponder:_surface];
}
-(BOOL)windowShouldClose:(NSWindow*)sender{if(_owner)_owner->callback(6,0,0,0,0,nullptr);return NO;}
-(void)windowDidResignKey:(NSNotification*)n{
    [self releaseFullscreenPresentation];[self closeImmersivePanel:NO];[_surface releaseInput];
}
-(void)windowDidBecomeKey:(NSNotification*)n{
    if(_immersive&&_toolbarBar.hidden&&_owner)[_owner->window makeFirstResponder:_surface];
    [self applyFullscreenPresentation];
}
-(void)windowDidResize:(NSNotification*)n{[self layoutImmersiveChrome];}
-(void)windowDidMove:(NSNotification*)n{if(_owner)_owner->callback(7,0,0,0,0,nullptr);}
-(void)windowDidChangeScreen:(NSNotification*)n{if(_owner){[self layoutImmersiveChrome];_owner->hdrAvailable=hdr_screen(_owner->window.screen);_owner->callback(7,0,0,0,0,nullptr);}}
-(void)windowDidChangeBackingProperties:(NSNotification*)n{[_surface updatePixels];}
-(void)windowDidMiniaturize:(NSNotification*)n{if(_owner)_owner->visible=false;[self closeImmersivePanel:NO];[_surface releaseInput];}
-(void)windowDidDeminiaturize:(NSNotification*)n{if(_owner)_owner->visible=true;[_surface updatePixels];}
-(void)scale:(id)sender {
    if(!_owner)return;
    [_surface releaseInput];_owner->presentation->Invalidate();_zoomGroup.hidden=_mode.indexOfSelectedItem!=4;
    _zoom.enabled=!_zoomGroup.hidden;_owner->callback(8,0,0,0,int32_t(_mode.indexOfSelectedItem),nullptr);
}
-(void)zoomChanged:(id)sender {
    _zoomValue.stringValue=[NSString stringWithFormat:@"%d%%",_zoom.intValue];
    if(_owner){[_surface releaseInput];_owner->presentation->Invalidate();_owner->callback(9,0,0,0,_zoom.intValue,nullptr);}
}
-(void)windowWillEnterFullScreen:(NSNotification*)n{_fullscreenTransition=YES;[self setImmersiveLayout:YES];}
-(void)windowDidEnterFullScreen:(NSNotification*)n{
    _fullscreenTransition=NO;_full.title=@"退出全屏";[self setImmersiveLayout:YES];[self layoutImmersiveChrome];
    [self applyFullscreenPresentation];
}
-(void)windowWillExitFullScreen:(NSNotification*)n{
    _fullscreenTransition=YES;[self releaseFullscreenPresentation];[self setImmersiveLayout:NO];
}
-(void)windowDidExitFullScreen:(NSNotification*)n{
    _fullscreenTransition=NO;[self releaseFullscreenPresentation];_full.title=@"全屏";[self setImmersiveLayout:NO];
}
-(void)windowDidFailToEnterFullScreen:(NSWindow*)window{
    _fullscreenTransition=NO;[self releaseFullscreenPresentation];_full.title=@"全屏";[self setImmersiveLayout:NO];
}
-(void)windowDidFailToExitFullScreen:(NSWindow*)window{
    _fullscreenTransition=NO;_full.title=@"退出全屏";[self setImmersiveLayout:YES];[self layoutImmersiveChrome];[self applyFullscreenPresentation];
}
-(void)panChanged:(NSButton*)sender{[_surface releaseInput];_surface.pan=sender.state==NSControlStateValueOn;}
-(void)controlChanged:(NSButton*)sender{if(_owner){_controlPreference=sender.state==NSControlStateValueOn;if(!_controlPreference)[_surface releaseInput];_owner->input=_controlPreference;[_surface refreshPointer];}}
-(void)systemScaleAction:(NSMenuItem*)sender {
    if(!_owner||!_systemScaleMenu.enabled||sender.tag<0||sender.tag>127)return;
    [_surface releaseInput];_owner->callback(13,0,0,_scaleGeneration,int32_t(sender.tag),nullptr);
}
-(void)clipboardAction:(NSMenuItem*)sender {
    if(!_owner||!_clipboardMenu.enabled)return;
    NSInteger index=sender.tag;
    if(index==1||index==2){[_surface releaseInput];_owner->callback(11,0,0,0,index==1?1:0,nullptr);}
}
-(void)toggleAudio:(NSButton*)sender {
    if(!_owner||!sender.enabled)return;
    BOOL mute=![sender.title isEqualToString:@"取消静音"];
    sender.title=mute?@"取消静音":@"静音";_owner->callback(12,0,0,0,mute?1:0,nullptr);
}
-(void)fullscreen:(id)sender{if(_owner){[self closeImmersivePanel:NO];[_owner->window toggleFullScreen:nil];}}
-(void)disconnect:(id)sender{if(_owner)_owner->callback(6,0,0,0,0,nullptr);}
@end

int32_t nr_mac_ui_run(NrMacUiCallback callback){
    if(!NSThread.isMainThread||!callback)return -1;
    @autoreleasepool {
        [NSApplication sharedApplication];[NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
        mainController=[NRMain new];mainController.callback=callback;NSApp.delegate=mainController;
        [NSApp run];NSApp.delegate=nil;mainController=nil;return 0;
    }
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
NrMacVideoView* nr_create_video_view(const char* title,NrMacVideoCallback callback){
    // Construction is independent of activation, including the initial
    // layout. The public open entry point presents the completed window.
    if(!NSThread.isMainThread||!callback)return nullptr;
    NSString* t=str(title);
    auto owner=std::make_unique<NrMacVideoView>();owner->callback=callback;
    id<MTLDevice> device=MTLCreateSystemDefaultDevice();if(!device)return nullptr;
    owner->window=[[NSWindow alloc]initWithContentRect:NSMakeRect(0,0,1150,760)
        styleMask:NSWindowStyleMaskTitled|NSWindowStyleMaskClosable|NSWindowStyleMaskMiniaturizable|NSWindowStyleMaskResizable
        backing:NSBackingStoreBuffered defer:NO];
    owner->window.title=t;owner->window.minSize=NSMakeSize(1140,380);
    owner->window.releasedWhenClosed=NO;owner->window.acceptsMouseMovedEvents=YES;
    NRSurface* surface=[[NRSurface alloc]initWithFrame:NSMakeRect(0,0,100,100)];
    surface.owner=owner.get();surface.wantsLayer=YES;
    owner->layer=[CAMetalLayer layer];owner->layer.device=device;owner->layer.pixelFormat=MTLPixelFormatBGRA8Unorm;
    owner->layer.framebufferOnly=NO;owner->layer.maximumDrawableCount=2;owner->layer.allowsNextDrawableTimeout=YES;
    owner->layer.displaySyncEnabled=![NSUserDefaults.standardUserDefaults boolForKey:@"LowLatencyPresentation"];
    surface.layer=owner->layer;owner->surface=surface;
    NRVideoDelegate* delegate=[NRVideoDelegate new];delegate.owner=owner.get();delegate.surface=surface;owner->delegate=delegate;owner->window.delegate=delegate;
    delegate.mode=[[NSPopUpButton alloc]initWithFrame:NSZeroRect pullsDown:NO];
    [delegate.mode addItemsWithTitles:@[@"自适应",@"实际大小 1:1",@"填充",@"拉伸",@"自定义画面倍率"]];
    delegate.mode.target=delegate;delegate.mode.action=@selector(scale:);
    delegate.zoom=[NSSlider sliderWithValue:100 minValue:25 maxValue:400 target:delegate action:@selector(zoomChanged:)];
    [delegate.zoom.widthAnchor constraintEqualToConstant:110].active=YES;delegate.zoom.enabled=NO;
    delegate.control=[NSButton checkboxWithTitle:@"键鼠控制" target:delegate action:@selector(controlChanged:)];delegate.control.enabled=NO;delegate.controlPreference=YES;
    delegate.zoomValue=caption(@"100%");[delegate.zoomValue.widthAnchor constraintEqualToConstant:39].active=YES;
    delegate.zoomGroup=row(@[delegate.zoom,delegate.zoomValue]);delegate.zoomGroup.hidden=YES;
    delegate.full=button(@"全屏",delegate,@selector(fullscreen:));
    delegate.clipboardMenu=[[NSPopUpButton alloc]initWithFrame:NSZeroRect pullsDown:YES];
    [delegate.clipboardMenu addItemsWithTitles:@[@"剪贴板",@"发送本机文本",@"接收远端文本"]];
    for(NSInteger i=1;i<=2;++i){
        NSMenuItem* item=[delegate.clipboardMenu itemAtIndex:i];item.tag=i;item.target=delegate;item.action=@selector(clipboardAction:);
    }
    delegate.clipboardMenu.enabled=NO;
    delegate.systemScaleMenu=[[NSPopUpButton alloc]initWithFrame:NSZeroRect pullsDown:YES];
    [delegate.systemScaleMenu addItemWithTitle:@"系统缩放"];
    delegate.systemScaleMenu.enabled=NO;
    delegate.systemScaleMenu.toolTip=@"调整被控系统显示比例，不改变本地画面倍率";
    delegate.audioMute=button(@"静音",delegate,@selector(toggleAudio:));delegate.audioMute.enabled=NO;
    auto disconnect=button(@"断开桌面",delegate,@selector(disconnect:));disconnect.bezelColor=rgb(0xba4053);
    // Both layouts use the very same live controls. No duplicated scale,
    // permission, mute or input state to synchronize across transitions.
    delegate.panelHeading=heading(@"远程控制",14);
    delegate.panelStatus=caption(@"正在建立远程桌面...");
    delegate.panelStatus.maximumNumberOfLines=4;delegate.panelStatus.selectable=YES;
    delegate.panelStatus.lineBreakMode=NSLineBreakByTruncatingTail;
    [delegate.panelStatus.widthAnchor constraintEqualToConstant:312].active=YES;
    [delegate.panelStatus.heightAnchor constraintEqualToConstant:58].active=YES;
    delegate.toolbarSpacer=spacer();
    auto inputs=row(@[[NSButton checkboxWithTitle:@"拖拽平移" target:delegate action:@selector(panChanged:)],delegate.control]);
    auto actions=row(@[delegate.audioMute,delegate.full,disconnect]);
    auto toolbar=row(@[delegate.panelHeading,delegate.systemScaleMenu,caption(@"画面适配"),delegate.mode,delegate.zoomGroup,
        delegate.toolbarSpacer,inputs,delegate.clipboardMenu,actions,delegate.panelStatus]);
    toolbar.detachesHiddenViews=YES;toolbar.spacing=10;delegate.toolbar=toolbar;
    delegate.panelHeading.hidden=YES;delegate.panelStatus.hidden=YES;
    owner->status=caption(@"正在建立远程桌面...");owner->status.textColor=rgb(0xd6e0f0);
    auto content=owner->window.contentView;content.appearance=[NSAppearance appearanceNamed:NSAppearanceNameAqua];
    content.wantsLayer=YES;content.layer.backgroundColor=rgb(0x172238).CGColor;
    auto bar=painted(0xffffff);bar.translatesAutoresizingMaskIntoConstraints=NO;fill(bar,toolbar,12);
    toolbar.translatesAutoresizingMaskIntoConstraints=NO;surface.translatesAutoresizingMaskIntoConstraints=NO;
    owner->status.translatesAutoresizingMaskIntoConstraints=NO;
    [content addSubview:surface];[content addSubview:owner->status];[content addSubview:bar positioned:NSWindowAbove relativeTo:surface];
    delegate.toolbarBar=bar;delegate.statusLabel=owner->status;
    auto capsule=[[NRFullscreenCapsule alloc]initWithFrame:NSMakeRect(0,0,56,18)];
    capsule.bordered=NO;capsule.imagePosition=NSImageOnly;
    capsule.image=[NSImage imageWithSystemSymbolName:@"chevron.down" accessibilityDescription:nil];
    capsule.contentTintColor=NSColor.whiteColor;
    capsule.wantsLayer=YES;capsule.layer.backgroundColor=[NSColor colorWithWhite:0.08 alpha:0.80].CGColor;
    capsule.layer.cornerRadius=9;capsule.toolTip=@"点击展开远控菜单，左右拖动调整位置";
    [capsule setAccessibilityLabel:@"展开远控菜单"];capsule.hidden=YES;
    capsule.target=delegate;capsule.action=@selector(toggleImmersivePanel:);
    __weak NRVideoDelegate* weakDelegate=delegate;
    capsule.beginInteraction=^{
        NRVideoDelegate* d=weakDelegate;
        if(d&&d.owner){[d.surface releaseInput];[d.owner->window makeFirstResponder:d.capsule];}
    };
    capsule.moveBy=^(CGFloat delta,BOOL finished){[weakDelegate moveCapsule:delta finished:finished];};
    delegate.capsule=capsule;
    id saved=[NSUserDefaults.standardUserDefaults objectForKey:@"FullscreenCapsulePosition"];
    CGFloat position=[saved isKindOfClass:NSNumber.class]?[saved doubleValue]:0.5;
    delegate.capsulePosition=std::isfinite(position)?std::clamp(position,CGFloat(0),CGFloat(1)):0.5;
    [content addSubview:capsule positioned:NSWindowAbove relativeTo:bar];
    delegate.normalBarLayout=@[
        [bar.heightAnchor constraintEqualToConstant:48],
        [bar.leadingAnchor constraintEqualToAnchor:content.leadingAnchor],
        [bar.trailingAnchor constraintEqualToAnchor:content.trailingAnchor],
        [bar.topAnchor constraintEqualToAnchor:content.topAnchor]];
    delegate.panelCenter=[bar.centerXAnchor constraintEqualToAnchor:content.leadingAnchor];
    delegate.panelTop=[bar.topAnchor constraintEqualToAnchor:content.topAnchor constant:30];
    delegate.panelWidth=[bar.widthAnchor constraintEqualToConstant:340];
    delegate.panelBarLayout=@[delegate.panelCenter,delegate.panelTop,delegate.panelWidth];
    [NSLayoutConstraint activateConstraints:delegate.normalBarLayout];
    [NSLayoutConstraint activateConstraints:@[
        [surface.leadingAnchor constraintEqualToAnchor:content.leadingAnchor],
        [surface.trailingAnchor constraintEqualToAnchor:content.trailingAnchor],
        [owner->status.leadingAnchor constraintEqualToAnchor:content.leadingAnchor constant:10],
        [owner->status.trailingAnchor constraintEqualToAnchor:content.trailingAnchor constant:-10],
        [owner->status.bottomAnchor constraintEqualToAnchor:content.bottomAnchor constant:-8]]];
    delegate.normalLayout=@[[surface.topAnchor constraintEqualToAnchor:bar.bottomAnchor],
        [surface.bottomAnchor constraintEqualToAnchor:owner->status.topAnchor constant:-8]];
    delegate.fullscreenLayout=@[[surface.topAnchor constraintEqualToAnchor:content.topAnchor],
        [surface.bottomAnchor constraintEqualToAnchor:content.bottomAnchor]];
    [NSLayoutConstraint activateConstraints:delegate.normalLayout];
    [owner->window center];
    [content layoutSubtreeIfNeeded];[surface updatePixels];
    owner->hdrAvailable=hdr_screen(owner->window.screen);return owner.release();
}
NrMacVideoView* nr_mac_ui_video_open(const char* title,NrMacVideoCallback callback){
    __block NrMacVideoView* result=nullptr;
    main_sync(^{
        result=nr_create_video_view(title,callback);if(!result)return;
        mainController.activeVideoLayer=result->layer;
        [result->window makeKeyAndOrderFront:nil];[result->window makeFirstResponder:result->surface];
        [result->window.contentView layoutSubtreeIfNeeded];[(NRSurface*)result->surface updatePixels];
        result->hdrAvailable=hdr_screen(result->window.screen);
    });
    return result;
}
uint32_t nr_mac_display_hdr(uint32_t display){
    __block bool supported=false;main_sync(^{
        for(NSScreen* screen in NSScreen.screens){
            NSNumber* id=screen.deviceDescription[@"NSScreenNumber"];
            if(id&&id.unsignedIntValue==display){supported=hdr_screen(screen);break;}
        }
    });return supported?1u:0u;
}
int32_t nr_mac_ui_video_colour(NrMacVideoView* v,uint32_t hdr){
    if(!v||hdr>1)return -1;
    __block int32_t result=-2;main_sync(^{
        v->hdrAvailable=hdr_screen(v->window.screen);
        if(hdr&&!v->hdrAvailable)return;
        auto color=CGColorSpaceCreateWithName(hdr?kCGColorSpaceExtendedLinearSRGB:kCGColorSpaceSRGB);
        if(!color)return;
        v->layer.pixelFormat=hdr?MTLPixelFormatRGBA16Float:MTLPixelFormatBGRA8Unorm;
        v->layer.colorspace=color;
        v->layer.wantsExtendedDynamicRangeContent=hdr!=0;
        CGColorSpaceRelease(color);result=0;
    });return result;
}
void nr_mac_ui_video_close(NrMacVideoView* v){if(!v)return;main_sync(^{
    v->visible=false;v->input=false;v->presentation->Invalidate();
    if(mainController.activeVideoLayer==v->layer)mainController.activeVideoLayer=nil;
    [(NRSurface*)v->surface releaseInput];
    auto delegate=(NRVideoDelegate*)v->delegate;[delegate releaseFullscreenPresentation];[delegate closeImmersivePanel:NO];
    ((NRSurface*)v->surface).owner=nullptr;delegate.owner=nullptr;
    v->window.delegate=nil;[v->window close];delete v;
});}
void nr_mac_ui_video_status(NrMacVideoView* v,const char* text){if(!v)return;NSString* s=str(text);
    main_sync(^{
        v->status.stringValue=s?:@"";
        auto info=((NRVideoDelegate*)v->delegate).panelStatus;
        info.stringValue=s?:@"";info.toolTip=info.stringValue;
    });}
void nr_mac_ui_video_input(NrMacVideoView* v,uint32_t enabled){if(!v)return;main_sync(^{
    auto d=(NRVideoDelegate*)v->delegate;
    if(!enabled)[d.surface releaseInput];
    d.control.enabled=enabled!=0;
    bool active=enabled&&d.controlPreference;
    d.control.state=active?NSControlStateValueOn:NSControlStateValueOff;v->input=active;[d.surface refreshPointer];
});}
void nr_mac_ui_video_cursor(NrMacVideoView* v,uint32_t enabled,uint32_t visible,uint32_t on_display,
    int32_t x,int32_t y,uint64_t shape,uint32_t width,uint32_t height,uint32_t hx,uint32_t hy,const uint8_t* rgba,uint32_t length){
    if(!v)return;main_sync(^{
        [(NRSurface*)v->surface cursorState:enabled!=0 visible:visible!=0 onDisplay:on_display!=0 x:x y:y
            shape:shape width:width height:height hotspotX:hx hotspotY:hy rgba:rgba length:length];
    });
}
void nr_mac_ui_video_audio(NrMacVideoView* v,uint32_t enabled,uint32_t muted){
    if(!v)return;main_sync(^{auto b=((NRVideoDelegate*)v->delegate).audioMute;b.enabled=enabled!=0;b.title=muted?@"取消静音":@"静音";});
}
void nr_mac_ui_video_system_scale(NrMacVideoView* v,const char* value){
    if(!v||!value)return;
    NSString* s=str(value);
    main_sync(^{
        NSData* data=[s dataUsingEncoding:NSUTF8StringEncoding];
        NSDictionary* d=data?[NSJSONSerialization JSONObjectWithData:data options:0 error:nil]:nil;
        auto delegate=(NRVideoDelegate*)v->delegate;auto menu=delegate.systemScaleMenu;
        [menu removeAllItems];[menu addItemWithTitle:d[@"title"]?:@"系统缩放"];
        delegate.scaleGeneration=[d[@"generation"] unsignedIntValue];
        NSArray* options=d[@"options"];
        if(![options isKindOfClass:NSArray.class]){menu.enabled=NO;return;}
        [menu addItemWithTitle:[d[@"mode"] boolValue]?@"macOS 逻辑桌面（原生采集模式）":@"系统比例（保持分辨率）"];
        menu.lastItem.enabled=NO;
        menu.autoenablesItems=NO;
        for(NSUInteger i=0;i<options.count&&i<128;++i){
            NSDictionary* option=options[i];
            [menu addItemWithTitle:option[@"label"]];
            auto item=menu.lastItem;item.tag=i;item.target=delegate;item.action=@selector(systemScaleAction:);item.enabled=YES;
            item.state=[option[@"current"] boolValue]?NSControlStateValueOn:NSControlStateValueOff;
        }
        if([d[@"dynamic"] boolValue]){
            [menu addItemWithTitle:[d[@"mode"] boolValue]?@"手动选择 HiDPI 后暂停分辨率跟随":@"手动比例不影响分辨率跟随"];menu.lastItem.enabled=NO;
        }
        menu.enabled=[d[@"enabled"] boolValue]&&options.count>=2;
    });
}
void nr_mac_ui_video_clipboard(NrMacVideoView* v,uint32_t enabled){
    if(!v)return;
    main_sync(^{((NRVideoDelegate*)v->delegate).clipboardMenu.enabled=enabled!=0;});
}
int32_t nr_mac_ui_video_size(NrMacVideoView* v,uint32_t* width,uint32_t* height){
    if(!v||!width||!height)return -1;*width=v->width;*height=v->height;return 0;
}
int32_t nr_mac_ui_video_display(NrMacVideoView* v,NrMacDisplay* display){
    if(!v||!display)return -1;__block BOOL ok=NO;
    main_sync(^{NSNumber* id=v->window.screen.deviceDescription[@"NSScreenNumber"];if(id)ok=nr_read_display(id.unsignedIntValue,*display);});
    return ok?0:-2;
}

namespace {
bool clipboard_console_active(){
    auto session=CGSessionCopyCurrentDictionary();if(!session)return false;
    bool ok=CFDictionaryGetValue(session,kCGSessionOnConsoleKey)==kCFBooleanTrue&&
        CFDictionaryGetValue(session,kCGSessionLoginDoneKey)==kCFBooleanTrue;
    CFRelease(session);return ok;
}
}
int32_t nr_mac_clipboard_read(uint8_t* data,uint32_t capacity,uint32_t* count) {
    if(!data||!count||capacity==0||capacity>128*1024)return -1;
    *count=0;__block int32_t result=1;
    main_sync(^{
        @autoreleasepool {
            if(!clipboard_console_active()){result=-4;return;}
            NSPasteboard* board=NSPasteboard.generalPasteboard;
            if(![board.types containsObject:NSPasteboardTypeString])return;
            NSString* text=[board stringForType:NSPasteboardTypeString];
            if(!text.length)return;
            NSUInteger length=[text lengthOfBytesUsingEncoding:NSUTF8StringEncoding];
            if(!length||length>capacity){result=-2;return;}
            NSData* bytes=[text dataUsingEncoding:NSUTF8StringEncoding allowLossyConversion:NO];
            if(!bytes||bytes.length!=length||memchr(bytes.bytes,0,length)){result=-3;return;}
            memcpy(data,bytes.bytes,length);*count=uint32_t(length);result=0;
        }
    });
    return result;
}
int32_t nr_mac_clipboard_write(const uint8_t* data,uint32_t count) {
    if(!data||!count||count>128*1024||memchr(data,0,count))return -1;
    __block int32_t result=-2;
    main_sync(^{
        @autoreleasepool {
            if(!clipboard_console_active()){result=-4;return;}
            NSString* text=[[NSString alloc]initWithBytes:data length:count encoding:NSUTF8StringEncoding];
            if(!text.length)return;
            NSPasteboard* board=NSPasteboard.generalPasteboard;
            [board clearContents];
            result=[board setString:text forType:NSPasteboardTypeString]?0:-3;
        }
    });
    return result;
}
