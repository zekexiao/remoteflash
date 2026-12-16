// Delivers remoteflash:// URLs opened through LaunchServices to managed code.
// Registered from the managed desktop head before Avalonia starts its loop.

#import <AppKit/AppKit.h>

static void (*g_urlHandler)(const char*) = nullptr;

@interface RFUrlEvents : NSObject
@end

@implementation RFUrlEvents
- (void)handleGetURL:(NSAppleEventDescriptor*)event withReplyEvent:(NSAppleEventDescriptor*)reply {
    (void)reply;
    NSString* value = [[event paramDescriptorForKeyword:keyDirectObject] stringValue];
    if (value && value.length > 0 && g_urlHandler) {
        const char* utf8 = value.UTF8String;
        if (utf8)
            g_urlHandler(utf8);
    }
}
@end

extern "C" __attribute__((visibility("default"))) void rf_mac_set_url_handler(void (*handler)(const char*)) {
    g_urlHandler = handler;
    static RFUrlEvents* events = nil;
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        events = [[RFUrlEvents alloc] init];
        [[NSAppleEventManager sharedAppleEventManager]
            setEventHandler:events
                andSelector:@selector(handleGetURL:withReplyEvent:)
              forEventClass:kInternetEventClass
                 andEventID:kAEGetURL];
    });
}
