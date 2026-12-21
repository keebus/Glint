#import <AppKit/AppKit.h>
#import <ApplicationServices/ApplicationServices.h>
#import <ImageIO/ImageIO.h>
#import <QuartzCore/QuartzCore.h>
#import <ScreenCaptureKit/ScreenCaptureKit.h>
#include <stdbool.h>
#include <unistd.h>

typedef struct { int32_t x, y; } ScreenPoint;
typedef struct {
    void *png;
    int32_t length, x, y, width, height, imageWidth, imageHeight;
    char *title;
} Screenshot;

static char *Message(NSString *text) { return strdup(text.UTF8String); }
void GlintFree(void *memory) { free(memory); }

static NSSound *voiceSound;

void GlintStopVoice(void) {
    [voiceSound stop];
    voiceSound = nil;
}

int GlintPlayVoice(const void *wave, int length) {
    GlintStopVoice();
    voiceSound = [[NSSound alloc] initWithData:[NSData dataWithBytes:wave length:length]];
    if ([voiceSound play]) return 1;
    voiceSound = nil;
    return 0;
}

static NSArray<NSDictionary *> *VisibleWindows(void) {
    CFArrayRef info = CGWindowListCopyWindowInfo(
        kCGWindowListOptionOnScreenOnly | kCGWindowListExcludeDesktopElements, kCGNullWindowID);
    NSArray<NSDictionary *> *windows = CFBridgingRelease(info);
    NSMutableArray *result = [NSMutableArray array];
    for (NSDictionary *window in windows) {
        if ([window[(__bridge NSString *)kCGWindowLayer] intValue] != 0 ||
            [window[(__bridge NSString *)kCGWindowOwnerPID] intValue] == getpid()) continue;
        [result addObject:window];
    }
    return result;
}

static NSString *WindowTitle(NSDictionary *window) {
    NSString *title = window[(__bridge NSString *)kCGWindowName];
    return title.length ? title : window[(__bridge NSString *)kCGWindowOwnerName];
}

static NSDictionary *FindWindow(NSArray<NSDictionary *> *windows, NSString *query) {
    for (NSDictionary *window in windows)
        if ([WindowTitle(window) localizedCaseInsensitiveContainsString:query]) return window;
    for (NSDictionary *window in windows)
        if ([window[(__bridge NSString *)kCGWindowOwnerName] localizedCaseInsensitiveContainsString:query])
            return window;
    return nil;
}

char *GlintListWindows(void) {
    @autoreleasepool {
        NSMutableString *text = [NSMutableString stringWithString:@"Visible windows (front to back):"];
        for (NSDictionary *window in VisibleWindows()) {
            CGRect bounds;
            if (!CGRectMakeWithDictionaryRepresentation(
                    (__bridge CFDictionaryRef)window[(__bridge NSString *)kCGWindowBounds], &bounds)) continue;
            [text appendFormat:@"\n- %@ (%@), at (%.0f, %.0f), %.0f×%.0f screen points", WindowTitle(window),
                window[(__bridge NSString *)kCGWindowOwnerName], bounds.origin.x, bounds.origin.y,
                bounds.size.width, bounds.size.height];
            if (text.length > 8000) break;
        }
        return Message(text);
    }
}

char *GlintFocusWindow(const char *query, char **focused) {
    @autoreleasepool {
        NSDictionary *window = FindWindow(VisibleWindows(), @(query));
        if (!window) return Message(@"No visible window matches. Use list_windows to find a target.");
        pid_t pid = [window[(__bridge NSString *)kCGWindowOwnerPID] intValue];
        NSString *title = window[(__bridge NSString *)kCGWindowName];
        NSRunningApplication *app = [NSRunningApplication runningApplicationWithProcessIdentifier:pid];
        if (!app || ![app activateWithOptions:0])
            return Message(@"macOS could not activate the target application. Try clicking its window.");
        if (title.length) {
            AXUIElementRef axApp = AXUIElementCreateApplication(pid);
            CFTypeRef value = NULL;
            if (AXUIElementCopyAttributeValue(axApp, kAXWindowsAttribute, &value) == kAXErrorSuccess) {
                for (id object in CFBridgingRelease(value)) {
                    AXUIElementRef axWindow = (__bridge AXUIElementRef)object;
                    CFTypeRef name = NULL;
                    if (AXUIElementCopyAttributeValue(axWindow, kAXTitleAttribute, &name) != kAXErrorSuccess)
                        continue;
                    if ([CFBridgingRelease(name) isEqualToString:title]) {
                        AXUIElementPerformAction(axWindow, kAXRaiseAction);
                        break;
                    }
                }
            }
            CFRelease(axApp);
        }
        *focused = Message([NSString stringWithFormat:@"Activated %@. Verify the target with a screenshot.",
            WindowTitle(window)]);
        return NULL;
    }
}

static SCShareableContent *ShareableContent(void) {
    __block SCShareableContent *content;
    dispatch_semaphore_t ready = dispatch_semaphore_create(0);
    [SCShareableContent getShareableContentExcludingDesktopWindows:NO onScreenWindowsOnly:YES
        completionHandler:^(SCShareableContent *result, NSError *error) {
            content = result;
            dispatch_semaphore_signal(ready);
        }];
    return dispatch_semaphore_wait(ready, dispatch_time(DISPATCH_TIME_NOW, 8 * NSEC_PER_SEC)) == 0 ? content : nil;
}

static CGImageRef CapturePart(SCDisplay *display, NSArray<SCRunningApplication *> *excluded,
    CGRect area, size_t width, size_t height) {
    SCContentFilter *filter = [[SCContentFilter alloc] initWithDisplay:display
        excludingApplications:excluded exceptingWindows:@[]];
    SCStreamConfiguration *configuration = [SCStreamConfiguration new];
    configuration.showsCursor = NO;
    configuration.sourceRect = CGRectOffset(area, -display.frame.origin.x, -display.frame.origin.y);
    configuration.width = width;
    configuration.height = height;
    __block id retainedImage;
    dispatch_semaphore_t ready = dispatch_semaphore_create(0);
    [SCScreenshotManager captureImageWithFilter:filter configuration:configuration
        completionHandler:^(CGImageRef image, NSError *error) {
            if (image) retainedImage = CFBridgingRelease(CGImageRetain(image));
            dispatch_semaphore_signal(ready);
        }];
    if (dispatch_semaphore_wait(ready, dispatch_time(DISPATCH_TIME_NOW, 8 * NSEC_PER_SEC)) != 0 || !retainedImage)
        return NULL;
    return CGImageRetain((__bridge CGImageRef)retainedImage);
}

char *GlintCapture(int32_t mode, const char *query, int32_t x, int32_t y, int32_t width,
    int32_t height, int32_t maximum, Screenshot *shot) {
    if (!CGPreflightScreenCaptureAccess() && !CGRequestScreenCaptureAccess())
        return Message(@"Allow Glint under System Settings → Privacy & Security → Screen & System Audio Recording, then relaunch Glint.");
    @autoreleasepool {
        SCShareableContent *content = ShareableContent();
        if (!content.displays.count) return Message(@"No shareable macOS displays are available.");

        CGRect region = CGRectNull;
        NSString *title = nil;
        if (mode == 1) {
            region = CGRectMake(x, y, width, height);
        } else if (mode == 2 || mode == 3) {
            NSArray<NSDictionary *> *windows = VisibleWindows();
            NSDictionary *window = mode == 2 ? FindWindow(windows, @(query)) : windows.firstObject;
            if (!window || !CGRectMakeWithDictionaryRepresentation(
                    (__bridge CFDictionaryRef)window[(__bridge NSString *)kCGWindowBounds], &region))
                return Message(@"No visible window matches. Use list_windows to find a target.");
            title = WindowTitle(window);
        }

        CGRect covered = CGRectNull;
        for (SCDisplay *display in content.displays) {
            CGRect part = mode == 0 ? display.frame : CGRectIntersection(region, display.frame);
            if (!CGRectIsEmpty(part)) covered = CGRectUnion(covered, part);
        }
        if (CGRectIsEmpty(covered)) return Message(@"The capture rectangle does not intersect an active monitor.");
        covered = CGRectIntegral(covered);

        NSMutableArray<SCRunningApplication *> *excluded = [NSMutableArray array];
        for (SCRunningApplication *app in content.applications)
            if (app.processID == getpid()) [excluded addObject:app];

        double scale = fmin(2, maximum / fmax(covered.size.width, covered.size.height));
        size_t columns = MAX(1, lround(covered.size.width * scale));
        size_t rows = MAX(1, lround(covered.size.height * scale));
        CGColorSpaceRef colors = CGColorSpaceCreateDeviceRGB();
        CGContextRef context = CGBitmapContextCreate(NULL, columns, rows, 8, 0, colors, kCGImageAlphaNoneSkipLast);
        CGColorSpaceRelease(colors);
        if (!context) return Message(@"Could not allocate the screenshot.");

        for (SCDisplay *display in content.displays) {
            CGRect part = CGRectIntersection(covered, display.frame);
            if (CGRectIsEmpty(part)) continue;
            CGFloat left = round((CGRectGetMinX(part) - CGRectGetMinX(covered)) * scale);
            CGFloat right = round((CGRectGetMaxX(part) - CGRectGetMinX(covered)) * scale);
            CGFloat bottom = rows - round((CGRectGetMaxY(part) - CGRectGetMinY(covered)) * scale);
            CGFloat top = rows - round((CGRectGetMinY(part) - CGRectGetMinY(covered)) * scale);
            if (right <= left || top <= bottom) continue;
            CGImageRef image = CapturePart(display, excluded, part, right - left, top - bottom);
            if (!image) {
                CGContextRelease(context);
                return Message(@"ScreenCaptureKit could not capture a display. Check Screen Recording permission.");
            }
            CGContextDrawImage(context, CGRectMake(left, bottom, right - left, top - bottom), image);
            CGImageRelease(image);
        }

        CGImageRef image = CGBitmapContextCreateImage(context);
        CGContextRelease(context);
        if (!image) return Message(@"Could not render the screenshot.");
        NSMutableData *png = [NSMutableData data];
        CGImageDestinationRef encoder = CGImageDestinationCreateWithData((__bridge CFMutableDataRef)png,
            CFSTR("public.png"), 1, NULL);
        if (encoder) CGImageDestinationAddImage(encoder, image, NULL);
        CGImageRelease(image);
        bool encoded = encoder && CGImageDestinationFinalize(encoder);
        if (encoder) CFRelease(encoder);
        if (!encoded) return Message(@"Could not encode the screenshot.");
        void *bytes = malloc(png.length);
        if (!bytes) return Message(@"Could not allocate the encoded screenshot.");
        memcpy(bytes, png.bytes, png.length);
        *shot = (Screenshot){bytes, (int32_t)png.length, covered.origin.x, covered.origin.y,
            covered.size.width, covered.size.height, (int32_t)columns, (int32_t)rows, title ? Message(title) : NULL};
        return NULL;
    }
}

static const int64_t InjectedEventTag = 0x474C494E54;

static void PostEvent(CGEventRef event) {
    CGEventSetIntegerValueField(event, kCGEventSourceUserData, InjectedEventTag);
    CGEventPost(kCGHIDEventTap, event);
    CFRelease(event);
}

int32_t GlintCanControl(void) {
    if (AXIsProcessTrusted()) return 1;
    NSDictionary *options = @{(__bridge NSString *)kAXTrustedCheckOptionPrompt: @YES};
    return AXIsProcessTrustedWithOptions((__bridge CFDictionaryRef)options);
}

int32_t GlintIsOnDisplay(int32_t x, int32_t y) {
    uint32_t count = 0;
    CGDirectDisplayID display;
    return CGGetDisplaysWithPoint(CGPointMake(x, y), 1, &display, &count) == kCGErrorSuccess && count > 0;
}

int32_t GlintMouse(int32_t x, int32_t y, int32_t button, int32_t phase, int32_t clicks) {
    static const CGEventType events[][4] = {
        {kCGEventMouseMoved, kCGEventLeftMouseDown, kCGEventLeftMouseUp, kCGEventLeftMouseDragged},
        {kCGEventMouseMoved, kCGEventRightMouseDown, kCGEventRightMouseUp, kCGEventRightMouseDragged},
        {kCGEventMouseMoved, kCGEventOtherMouseDown, kCGEventOtherMouseUp, kCGEventOtherMouseDragged},
    };
    CGEventRef event = CGEventCreateMouseEvent(NULL, events[button][phase], CGPointMake(x, y), button);
    if (!event) return 0;
    if (clicks > 0) CGEventSetIntegerValueField(event, kCGMouseEventClickState, clicks);
    PostEvent(event);
    return 1;
}

int32_t GlintCursor(ScreenPoint *point) {
    CGEventRef event = CGEventCreate(NULL);
    if (!event) return 0;
    CGPoint position = CGEventGetLocation(event);
    CFRelease(event);
    *point = (ScreenPoint){lround(position.x), lround(position.y)};
    return 1;
}

int32_t GlintScroll(int32_t vertical, int32_t horizontal) {
    CGEventRef event = CGEventCreateScrollWheelEvent(NULL, kCGScrollEventUnitLine, 2, vertical, horizontal);
    if (!event) return 0;
    PostEvent(event);
    return 1;
}

int32_t GlintKey(uint16_t code, uint64_t flags, const UniChar *text, int32_t length) {
    CGEventRef down = CGEventCreateKeyboardEvent(NULL, code, true);
    CGEventRef up = CGEventCreateKeyboardEvent(NULL, code, false);
    if (!down || !up) {
        if (down) CFRelease(down);
        if (up) CFRelease(up);
        return 0;
    }
    CGEventSetFlags(down, flags);
    CGEventSetFlags(up, flags);
    if (length) CGEventKeyboardSetUnicodeString(down, length, text);
    PostEvent(down);
    PostEvent(up);
    return 1;
}

static NSMutableArray<NSWindow *> *frames;
static CFMachPortRef escapeTap;
static CFRunLoopSourceRef escapeSource;
static void (*escapePressed)(void);

static CGEventRef ObserveEscape(CGEventTapProxy proxy, CGEventType type, CGEventRef event, void *data) {
    if (type == kCGEventTapDisabledByTimeout || type == kCGEventTapDisabledByUserInput) {
        CGEventTapEnable(escapeTap, true);
    } else if (type == kCGEventKeyDown && CGEventGetIntegerValueField(event, kCGKeyboardEventKeycode) == 53 &&
               CGEventGetIntegerValueField(event, kCGEventSourceUserData) != InjectedEventTag) {
        if (escapePressed) escapePressed();
        return NULL;
    }
    return event;
}

void GlintShowFrames(void) {
    if (frames.count) return;
    frames = [NSMutableArray array];
    for (NSScreen *screen in NSScreen.screens) {
        NSWindow *window = [[NSWindow alloc] initWithContentRect:screen.frame
            styleMask:NSWindowStyleMaskBorderless backing:NSBackingStoreBuffered defer:NO];
        window.releasedWhenClosed = NO;
        window.ignoresMouseEvents = YES;
        window.opaque = NO;
        window.hasShadow = NO;
        window.backgroundColor = NSColor.clearColor;
        window.level = NSStatusWindowLevel;
        window.collectionBehavior = NSWindowCollectionBehaviorCanJoinAllSpaces |
            NSWindowCollectionBehaviorFullScreenAuxiliary | NSWindowCollectionBehaviorIgnoresCycle;
        window.contentView.wantsLayer = YES;
        window.contentView.layer.borderWidth = 5;
        window.contentView.layer.borderColor = NSColor.systemBlueColor.CGColor;
        [frames addObject:window];
        [window orderFrontRegardless];
    }
}

void GlintArmEscape(void (*callback)(void)) {
    if (!callback || !AXIsProcessTrusted() || escapeTap) return;
    escapeTap = CGEventTapCreate(kCGSessionEventTap, kCGHeadInsertEventTap, kCGEventTapOptionDefault,
        CGEventMaskBit(kCGEventKeyDown), ObserveEscape, NULL);
    if (!escapeTap) return;
    escapePressed = callback;
    escapeSource = CFMachPortCreateRunLoopSource(NULL, escapeTap, 0);
    if (escapeSource) CFRunLoopAddSource(CFRunLoopGetMain(), escapeSource, kCFRunLoopCommonModes);
}

void GlintHideFrames(void) {
    if (escapeSource) {
        CFRunLoopRemoveSource(CFRunLoopGetMain(), escapeSource, kCFRunLoopCommonModes);
        CFRelease(escapeSource);
        escapeSource = NULL;
    }
    if (escapeTap) {
        CFMachPortInvalidate(escapeTap);
        CFRelease(escapeTap);
        escapeTap = NULL;
    }
    escapePressed = NULL;
    for (NSWindow *window in frames) [window close];
    frames = nil;
}
