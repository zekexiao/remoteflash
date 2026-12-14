// CoreAnimation-backed video surface for the macOS Avalonia head.
//
// The decoded BGRA frame is wrapped in a CGImage and handed to CALayer on the
// main thread. RFVideoView is hit-test transparent: input stays with Avalonia,
// exactly as the disabled HTTRANSPARENT child window does on Windows.

#import <AppKit/AppKit.h>
#import <QuartzCore/QuartzCore.h>

#include <atomic>
#include <cstdlib>
#include <cstring>

#include "remoteflash/rf_ffi.h"

@interface RFVideoView : NSView {
@private
    std::atomic<uint64_t> sequence_;
    NSRect picture_;
}
@property(nonatomic, strong) CALayer* videoLayer;
- (void)setPicture:(NSRect)picture;
- (void)displayFrame:(const uint8_t*)bytes width:(int)width height:(int)height stride:(int)stride;
@end

static void releaseFrameBytes(void* info, const void*, size_t) {
    std::free(info);
}

@implementation RFVideoView

- (instancetype)initWithFrame:(NSRect)frame {
    self = [super initWithFrame:frame];
    if (!self)
        return nil;
    sequence_.store(0);
    self.wantsLayer = YES;
    self.layer.backgroundColor = NSColor.blackColor.CGColor;
    self.layer.masksToBounds = YES;
    _videoLayer = [CALayer layer];
    _videoLayer.contentsGravity = kCAGravityResize;
    _videoLayer.minificationFilter = kCAFilterTrilinear;
    _videoLayer.backgroundColor = NSColor.blackColor.CGColor;
    _videoLayer.actions = @{
        @"contents" : [NSNull null],
        @"bounds" : [NSNull null],
        @"position" : [NSNull null],
    };
    [self.layer addSublayer:_videoLayer];
    self.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
    return self;
}

- (void)layout {
    [super layout];
    NSRect rect = NSIsEmptyRect(picture_) ? self.bounds : picture_;
    if (!self.layer.geometryFlipped)
        rect.origin.y = NSHeight(self.bounds) - NSMaxY(rect);
    _videoLayer.frame = rect;
    _videoLayer.contentsScale = self.window.backingScaleFactor ?: 1.0;
}

- (void)setPicture:(NSRect)picture {
    picture_ = picture;
    [self setNeedsLayout:YES];
}

- (void)viewDidMoveToWindow {
    [super viewDidMoveToWindow];
    _videoLayer.contentsScale = self.window.backingScaleFactor ?: 1.0;
}

- (NSView*)hitTest:(NSPoint)point {
    (void)point;
    return nil;
}

- (BOOL)acceptsFirstResponder {
    return NO;
}

- (void)displayFrame:(const uint8_t*)bytes width:(int)width height:(int)height stride:(int)stride {
    if (!bytes || width <= 0 || height <= 0 || stride < width * 4)
        return;

    const size_t size = static_cast<size_t>(stride) * static_cast<size_t>(height);
    void* copy = std::malloc(size);
    if (!copy)
        return;
    std::memcpy(copy, bytes, size);
    const uint64_t sequence = sequence_.fetch_add(1) + 1;
    RFVideoView* view = [self retain];
    dispatch_async(dispatch_get_main_queue(), ^{
        if (sequence != view->sequence_.load()) {
            std::free(copy);
            [view release];
            return;
        }

        CGDataProviderRef provider = CGDataProviderCreateWithData(copy, copy, size, releaseFrameBytes);
        if (!provider)
            std::free(copy);
        CGColorSpaceRef colorSpace = CGColorSpaceCreateDeviceRGB();
        CGImageRef image = nullptr;
        if (provider && colorSpace) {
            const CGBitmapInfo bitmapInfo = static_cast<CGBitmapInfo>(
                static_cast<uint32_t>(kCGImageAlphaPremultipliedFirst) |
                static_cast<uint32_t>(kCGBitmapByteOrder32Little));
            image = CGImageCreate(static_cast<size_t>(width), static_cast<size_t>(height), 8, 32,
                                  static_cast<size_t>(stride), colorSpace, bitmapInfo, provider, nullptr, true,
                                  kCGRenderingIntentDefault);
        }
        if (image) {
            [CATransaction begin];
            [CATransaction setDisableActions:YES];
            view.videoLayer.contents = (__bridge id)image;
            [CATransaction commit];
            CGImageRelease(image);
        }
        if (provider)
            CGDataProviderRelease(provider);
        if (colorSpace)
            CGColorSpaceRelease(colorSpace);
        [view release];
    });
}

@end

extern "C" {

// Creates the video view and adds it below the attachment parent supplied by
// Avalonia. The initial reference is released by rf_mac_destroy_video_view.
RF_API void* rf_mac_create_video_view(void* parent) {
    if (!parent)
        return nullptr;
    NSView* parentView = static_cast<NSView*>(parent);
    RFVideoView* view = [[RFVideoView alloc] initWithFrame:parentView.bounds];
    [parentView addSubview:view];
    return view;
}

RF_API void rf_mac_destroy_video_view(void* nativeView) {
    if (!nativeView)
        return;
    RFVideoView* view = static_cast<RFVideoView*>(nativeView);
    [view removeFromSuperview];
    [view release];
}

RF_API void rf_mac_set_video_rect(void* nativeView, double x, double y, double width, double height) {
    RFVideoView* view = static_cast<RFVideoView*>(nativeView);
    [view setPicture:NSMakeRect(x, y, width, height)];
}

RF_API void rf_mac_display_frame(void* nativeView, const uint8_t* bytes, int width, int height, int stride) {
    if (!nativeView)
        return;
    RFVideoView* view = static_cast<RFVideoView*>(nativeView);
    [view displayFrame:bytes width:width height:height stride:stride];
}

}  // extern "C"
