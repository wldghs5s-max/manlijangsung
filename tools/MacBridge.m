#import <AppKit/AppKit.h>
#import <ApplicationServices/ApplicationServices.h>
#import <AudioToolbox/AudioToolbox.h>
#import <Carbon/Carbon.h>
#import <CoreGraphics/CoreGraphics.h>
#import <dlfcn.h>
#import <os/lock.h>
#import <pthread.h>
#import <stdio.h>
#import <stdatomic.h>
#import <string.h>

typedef CGImageRef (*CreateImageFn)(CGRect, uint32_t, uint32_t, uint32_t);

static CreateImageFn WindowImage(void) {
    static CreateImageFn fn;
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        fn = (CreateImageFn)dlsym(RTLD_DEFAULT, "CGWindowListCreateImage");
    });
    return fn;
}

typedef struct {
    uint32_t wid;
    pid_t pid;
    double x, y, w, h;
    int valid;
} WinGeom;

typedef struct {
    WinGeom window;
    double scale;
    int cropX, cropY, cropW, cropH;
    int fullW, fullH;
    int valid;
} FrameMap;

static os_unfair_lock gLock = OS_UNFAIR_LOCK_INIT;
static FrameMap gMap;

static void CopyCString(char *dest, int len, NSString *value) {
    if (dest == NULL || len <= 0)
        return;
    NSString *text = value ?: @"";
    const char *utf8 = text.UTF8String ?: "";
    strncpy(dest, utf8, (size_t)len - 1);
    dest[len - 1] = 0;
}

static WinGeom GeomFromDictionary(NSDictionary *info) {
    WinGeom geom = {0};
    NSDictionary *bounds = info[(id)kCGWindowBounds];
    if (![bounds isKindOfClass:[NSDictionary class]])
        return geom;
    geom.wid = [info[(id)kCGWindowNumber] unsignedIntValue];
    geom.pid = [info[(id)kCGWindowOwnerPID] intValue];
    geom.x = [bounds[@"X"] doubleValue];
    geom.y = [bounds[@"Y"] doubleValue];
    geom.w = [bounds[@"Width"] doubleValue];
    geom.h = [bounds[@"Height"] doubleValue];
    geom.valid = geom.wid != 0 && geom.w >= 200 && geom.h >= 200;
    return geom;
}

static double VisibleArea(CGRect rect) {
    double area = 0;
    for (NSScreen *screen in NSScreen.screens) {
        NSNumber *number = screen.deviceDescription[@"NSScreenNumber"];
        if (number == nil)
            continue;
        CGRect display = CGDisplayBounds((CGDirectDisplayID)number.unsignedIntValue);
        CGRect hit = CGRectIntersection(display, rect);
        if (!CGRectIsNull(hit) && !CGRectIsEmpty(hit))
            area += hit.size.width * hit.size.height;
    }
    return area;
}

static BOOL PointOnScreen(CGPoint point) {
    for (NSScreen *screen in NSScreen.screens) {
        NSNumber *number = screen.deviceDescription[@"NSScreenNumber"];
        if (number == nil)
            continue;
        if (CGRectContainsPoint(CGDisplayBounds((CGDirectDisplayID)number.unsignedIntValue), point))
            return YES;
    }
    return NO;
}

// 접근성 좌표는 이 맥에서 CGWindow와 같은 왼쪽 위 원점이다. 아래쪽이 원점인 Cocoa 좌표로 뒤집지 않는다.
static WinGeom AxWindow(pid_t pid) {
    WinGeom best = {0};
    if (pid <= 0)
        return best;
    AXUIElementRef app = AXUIElementCreateApplication(pid);
    CFTypeRef windowsRef = NULL;
    AXError copied = AXUIElementCopyAttributeValue(app, kAXWindowsAttribute, &windowsRef);
    if (copied != kAXErrorSuccess || windowsRef == NULL) {
        CFRelease(app);
        return best;
    }
    NSArray *windows = CFBridgingRelease(windowsRef);
    CFRelease(app);
    double bestArea = 0;
    for (id item in windows) {
        AXUIElementRef window = (__bridge AXUIElementRef)item;
        CFTypeRef posRef = NULL;
        CFTypeRef sizeRef = NULL;
        if (AXUIElementCopyAttributeValue(window, kAXPositionAttribute, &posRef) != kAXErrorSuccess || posRef == NULL)
            continue;
        if (AXUIElementCopyAttributeValue(window, kAXSizeAttribute, &sizeRef) != kAXErrorSuccess || sizeRef == NULL) {
            CFRelease(posRef);
            continue;
        }
        CGPoint pos = CGPointZero;
        CGSize size = CGSizeZero;
        BOOL posOk = AXValueGetValue((AXValueRef)posRef, kAXValueCGPointType, &pos);
        BOOL sizeOk = AXValueGetValue((AXValueRef)sizeRef, kAXValueCGSizeType, &size);
        CFRelease(posRef);
        CFRelease(sizeRef);
        if (!posOk || !sizeOk || size.width < 200 || size.height < 200)
            continue;
        double area = size.width * size.height;
        if (area <= bestArea)
            continue;
        bestArea = area;
        best.pid = pid;
        best.x = pos.x;
        best.y = pos.y;
        best.w = size.width;
        best.h = size.height;
        best.valid = 1;
    }
    return best;
}

static WinGeom PreferVisible(WinGeom candidate, WinGeom alternative) {
    if (!candidate.valid)
        return alternative;
    if (!alternative.valid)
        return candidate;
    double candidateArea = VisibleArea(CGRectMake(candidate.x, candidate.y, candidate.w, candidate.h));
    double alternativeArea = VisibleArea(CGRectMake(alternative.x, alternative.y, alternative.w, alternative.h));
    return alternativeArea > candidateArea ? alternative : candidate;
}

static WinGeom ResolveGeom(WinGeom listed) {
    if (!listed.valid)
        return listed;
    double visible = VisibleArea(CGRectMake(listed.x, listed.y, listed.w, listed.h));
    if (visible >= listed.w * listed.h * 0.8)
        return listed;
    WinGeom ax = AxWindow(listed.pid);
    if (!ax.valid)
        return listed;
    ax.wid = listed.wid;
    ax.pid = listed.pid;
    return PreferVisible(listed, ax);
}

static NSArray<NSDictionary *> *AllWindows(void) {
    CFArrayRef list = CGWindowListCopyWindowInfo(kCGWindowListOptionAll, kCGNullWindowID);
    if (list == NULL)
        return @[];
    return CFBridgingRelease(list);
}

static BOOL TitleMatches(NSDictionary *info, NSString *filter) {
    if (filter.length == 0)
        return YES;
    NSString *title = info[(id)kCGWindowName] ?: @"";
    NSString *owner = info[(id)kCGWindowOwnerName] ?: @"";
    return [title rangeOfString:filter options:NSCaseInsensitiveSearch].location != NSNotFound
        || [owner rangeOfString:filter options:NSCaseInsensitiveSearch].location != NSNotFound;
}

static BOOL IsGameWindow(NSDictionary *info, NSString *filter) {
    NSString *owner = info[(id)kCGWindowOwnerName] ?: @"";
    if ([owner rangeOfString:@"MapleStory Worlds" options:NSCaseInsensitiveSearch].location == NSNotFound)
        return NO;
    if (filter.length > 0 && !TitleMatches(info, filter))
        return NO;
    WinGeom geom = GeomFromDictionary(info);
    return geom.valid;
}

static WinGeom FindGame(NSString *filter) {
    WinGeom best = {0};
    double bestArea = 0;
    for (NSDictionary *info in AllWindows()) {
        if (!IsGameWindow(info, filter))
            continue;
        WinGeom geom = ResolveGeom(GeomFromDictionary(info));
        double area = geom.w * geom.h;
        if (area > bestArea) {
            best = geom;
            bestArea = area;
        }
    }
    return best;
}

static WinGeom GeomForWindow(uint32_t wid) {
    for (NSDictionary *info in AllWindows()) {
        if ([info[(id)kCGWindowNumber] unsignedIntValue] == wid)
            return ResolveGeom(GeomFromDictionary(info));
    }
    WinGeom missing = {0};
    return missing;
}

static CGFloat ScreenScale(void) {
    CGFloat scale = NSScreen.mainScreen.backingScaleFactor;
    return scale >= 1 ? scale : 2;
}

static void ActivatePid(pid_t pid) {
    NSRunningApplication *app = [NSRunningApplication runningApplicationWithProcessIdentifier:pid];
    if (app == nil)
        return;
    if (@available(macOS 14, *))
        [app activateWithOptions:NSApplicationActivateAllWindows | NSApplicationActivateIgnoringOtherApps];
    else
        [app activateWithOptions:NSApplicationActivateIgnoringOtherApps];
}

// 0x0 창(nProtect nosmain 등)이나 아주 작은 창(커서·입력 표시)은 덮개로 치지 않는다(12/6 검토: nosmain이 층 0, 0x0 창을 띄워 둠).
// 메뉴 막대처럼 얇고 넓은 창은 덮개로 친다.
static BOOL TinyBounds(CGRect bounds) {
    return bounds.size.width < 4 || bounds.size.height < 4 || bounds.size.width * bounds.size.height < 2500;
}

// 화면에서 맨 위에 있는 일반 창(층 0, 보이는 창, 50x50 이상)의 주인 pid.
// NSWorkspace.frontmostApplication은 런루프를 돌리지 않는 이 프로세스에서 갱신이 멈출 수 있어(12/6 검토) 쓰지 않는다.
static pid_t TopWindowPid(void) {
    CFArrayRef list = CGWindowListCopyWindowInfo(kCGWindowListOptionOnScreenOnly | kCGWindowListExcludeDesktopElements, kCGNullWindowID);
    if (list == NULL)
        return 0;
    pid_t owner = 0;
    for (NSDictionary *info in (__bridge NSArray *)list) {
        if ([info[(id)kCGWindowLayer] intValue] != 0)
            continue;
        NSNumber *alpha = info[(id)kCGWindowAlpha];
        if (alpha != nil && alpha.doubleValue <= 0.01)
            continue;
        CGRect bounds;
        if (!CGRectMakeWithDictionaryRepresentation((__bridge CFDictionaryRef)info[(id)kCGWindowBounds], &bounds) || TinyBounds(bounds))
            continue;
        owner = [info[(id)kCGWindowOwnerPID] intValue];
        break;
    }
    CFRelease(list);
    return owner;
}

// 키보드 초점이 있는 앱의 pid(접근성 시스템 전체 요소, 매번 새로 묻는다). 모르면 0.
// 층 0 창 순서만 보면 Spotlight·암호 입력 창·시스템 경고처럼 층 0이 아닌 창이 초점을 가져가도 게임이 앞이라고 본다.
static pid_t AxFocusedPid(void) {
    AXUIElementRef systemWide = AXUIElementCreateSystemWide();
    if (systemWide == NULL)
        return 0;
    // 시스템 전체 요소에 시간 제한을 걸면 이 프로세스의 모든 접근성 호출(창 맞추기 포함)에 걸리므로 걸지 않는다.
    CFTypeRef app = NULL;
    pid_t pid = 0;
    if (AXUIElementCopyAttributeValue(systemWide, kAXFocusedApplicationAttribute, &app) == kAXErrorSuccess && app != NULL) {
        if (CFGetTypeID(app) == AXUIElementGetTypeID())
            AXUIElementGetPid((AXUIElementRef)app, &pid);
        CFRelease(app);
    }
    CFRelease(systemWide);
    return pid;
}

// 입력기(한글 조합 창·입력 소스 표시)의 창은 클릭 덮개로 치지 않는다. 한글을 칠 때 입력칸 옆에 잠깐 뜬다.
static BOOL IsInputMethodPid(pid_t pid) {
    NSRunningApplication *app = [NSRunningApplication runningApplicationWithProcessIdentifier:pid];
    if (app == nil)
        return NO;
    NSString *bundle = app.bundleIdentifier.lowercaseString ?: @"";
    NSString *path = app.bundleURL.path ?: @"";
    return [bundle containsString:@"inputmethod"]
        || [bundle containsString:@"textinput"]
        || [path containsString:@"/Input Methods/"];
}

static char gBlockReason[256];

// 이 창이 화면 하나를 통째로 덮는지(Dock의 투명 창). 크기가 어느 화면과 거의 같으면 true.
static BOOL CoversWholeDisplay(CGRect bounds) {
    for (NSScreen *screen in NSScreen.screens) {
        NSNumber *number = screen.deviceDescription[@"NSScreenNumber"];
        if (number == nil)
            continue;
        CGRect display = CGDisplayBounds((CGDirectDisplayID)number.unsignedIntValue);
        if (fabs(display.origin.x - bounds.origin.x) <= 2 && fabs(display.origin.y - bounds.origin.y) <= 2
            && fabs(display.size.width - bounds.size.width) <= 2 && fabs(display.size.height - bounds.size.height) <= 2)
            return YES;
    }
    return NO;
}

static void NoteBlock(NSDictionary *info, const char *why) {
    NSString *owner = [info[(id)kCGWindowOwnerName] description] ?: @"?";
    NSString *name = [info[(id)kCGWindowName] description] ?: @"";
    NSString *reason = [NSString stringWithUTF8String:why] ?: @"";
    NSString *text = [NSString stringWithFormat:@"%@: %@ \"%@\" 층 %d", reason, owner, name, [info[(id)kCGWindowLayer] intValue]];
    CopyCString(gBlockReason, sizeof(gBlockReason), text);
}

// 이 점(전역 좌표, 포인트)을 누르면 pid의 창에 들어가는지.
// - 위에서부터 보며 이 점을 덮은 첫 창이 pid의 창이면 허용, 다른 앱의 일반 창(층 0)이면 거부.
// - 층 0보다 위(떠 있는 판·경고·알림·화면 보호기·잠금 화면)에 다른 앱 창이 덮고 있으면 거부.
//   Dock의 화면 전체 투명 창(층 20)·커서·입력기 창·50x50 미만 창은 덮개로 치지 않는다.
// - 아무 창도 이 점을 덮지 않으면(창 목록 좌표가 화면 밖으로 잘못 나온 경우) 게임 창 실제 위치(gameRect) 안일 때만 허용.
static BOOL PointOwnedByPid(CGPoint point, pid_t pid, CGRect gameRect) {
    gBlockReason[0] = 0;
    CFArrayRef list = CGWindowListCopyWindowInfo(kCGWindowListOptionOnScreenOnly | kCGWindowListExcludeDesktopElements, kCGNullWindowID);
    if (list == NULL) {
        CopyCString(gBlockReason, sizeof(gBlockReason), @"창 목록을 읽지 못함");
        return NO;
    }
    int cursorLevel = (int)CGWindowLevelForKey(kCGCursorWindowLevelKey);
    int result = -1;
    // 게임 본 창(200x200 이상)을 지나 그 아래 창에 이르렀으면, 창 목록의 게임 좌표가 틀렸더라도(화면 밖으로 나온 경우)
    // 그 아래 창은 게임 뒤에 있다. 이때는 게임 실제 위치(gameRect) 안이면 허용한다.
    BOOL passedGame = NO;
    for (NSDictionary *info in (__bridge NSArray *)list) {
        int layer = [info[(id)kCGWindowLayer] intValue];
        if (layer < 0 || layer >= cursorLevel)
            continue;
        NSNumber *alpha = info[(id)kCGWindowAlpha];
        if (alpha != nil && alpha.doubleValue <= 0.01)
            continue;
        CGRect bounds;
        if (!CGRectMakeWithDictionaryRepresentation((__bridge CFDictionaryRef)info[(id)kCGWindowBounds], &bounds) || TinyBounds(bounds))
            continue;
        pid_t owner = [info[(id)kCGWindowOwnerPID] intValue];
        if (!CGRectContainsPoint(bounds, point)) {
            if (owner == pid && layer == 0 && bounds.size.width >= 200 && bounds.size.height >= 200)
                passedGame = YES;
            continue;
        }
        if (owner == pid) {
            result = 1;
            break;
        }
        if (passedGame && CGRectContainsPoint(gameRect, point)) {
            result = 1;
            break;
        }
        if (layer == 0) {
            NoteBlock(info, "다른 앱 창이 덮음");
            result = 0;
            break;
        }
        NSString *ownerName = [info[(id)kCGWindowOwnerName] description] ?: @"";
        // Dock의 화면 전체 투명 창만 건너뛴다. 아이콘 막대·스택 팝업처럼 실제로 보이는 Dock 창은 덮개로 친다.
        if ([ownerName isEqualToString:@"Dock"] && layer == 20 && CoversWholeDisplay(bounds))
            continue;
        if (IsInputMethodPid(owner))
            continue;
        NoteBlock(info, "떠 있는 창이 덮음");
        result = 0;
        break;
    }
    CFRelease(list);
    if (result >= 0)
        return result == 1;
    if (CGRectContainsPoint(gameRect, point))
        return YES;
    CopyCString(gBlockReason, sizeof(gBlockReason), @"게임 창 밖");
    return NO;
}

// 게임이 키보드 초점을 가졌는지. 접근성으로 초점 앱을 알 수 있으면 그것으로 보고,
// 모르면(권한 없음·응답 없음) 층 0 맨 위 창으로 본다.
static BOOL FrontPid(pid_t pid) {
    if (pid <= 0)
        return NO;
    pid_t focused = AxFocusedPid();
    if (focused > 0)
        return focused == pid;
    return TopWindowPid() == pid;
}

static int FitAxWindow(pid_t pid, CGFloat width, CGFloat height, char *message, int messageLen) {
    NSDictionary *prompt = @{(__bridge id)kAXTrustedCheckOptionPrompt: @YES};
    if (!AXIsProcessTrustedWithOptions((__bridge CFDictionaryRef)prompt)) {
        CopyCString(message, messageLen, @"손쉬운 사용 권한이 없습니다. 시스템 설정에서 이 프로그램을 허용한 뒤 다시 실행하세요.");
        return 1;
    }

    AXUIElementRef app = AXUIElementCreateApplication(pid);
    CFTypeRef windowsRef = NULL;
    AXError copied = AXUIElementCopyAttributeValue(app, kAXWindowsAttribute, &windowsRef);
    if (copied != kAXErrorSuccess || windowsRef == NULL) {
        CFRelease(app);
        CopyCString(message, messageLen, [NSString stringWithFormat:@"게임 창 크기를 바꾸지 못했습니다. 손쉬운 사용 오류 %d", copied]);
        return 2;
    }

    NSArray *windows = CFBridgingRelease(windowsRef);
    AXUIElementRef best = NULL;
    CGFloat bestArea = 0;
    for (id item in windows) {
        AXUIElementRef window = (__bridge AXUIElementRef)item;
        CFTypeRef sizeRef = NULL;
        if (AXUIElementCopyAttributeValue(window, kAXSizeAttribute, &sizeRef) != kAXErrorSuccess || sizeRef == NULL)
            continue;
        CGSize size;
        BOOL ok = AXValueGetValue((AXValueRef)sizeRef, kAXValueCGSizeType, &size);
        CFRelease(sizeRef);
        if (!ok)
            continue;
        CGFloat area = size.width * size.height;
        if (area > bestArea) {
            bestArea = area;
            best = window;
        }
    }
    if (best == NULL) {
        CFRelease(app);
        CopyCString(message, messageLen, @"게임 창 크기를 바꾸지 못했습니다. 창 목록이 비어 있습니다.");
        return 2;
    }

    CFTypeRef fullRef = NULL;
    if (AXUIElementCopyAttributeValue(best, CFSTR("AXFullScreen"), &fullRef) == kAXErrorSuccess && fullRef != NULL)
        CFRelease(fullRef);
    CFTypeRef off = kCFBooleanFalse;
    AXUIElementSetAttributeValue(best, CFSTR("AXFullScreen"), off);

    CGSize size = CGSizeMake(width, height);
    AXValueRef sizeValue = AXValueCreate(kAXValueCGSizeType, &size);
    AXError sized = AXUIElementSetAttributeValue(best, kAXSizeAttribute, sizeValue);
    CFRelease(sizeValue);

    CGPoint origin = CGPointMake(40, 60);
    AXValueRef originValue = AXValueCreate(kAXValueCGPointType, &origin);
    AXUIElementSetAttributeValue(best, kAXPositionAttribute, originValue);
    CFRelease(originValue);
    CFRelease(app);

    if (sized != kAXErrorSuccess) {
        CopyCString(message, messageLen, [NSString stringWithFormat:@"게임 창 크기를 1920×1080으로 맞추지 못했습니다. 오류 %d", sized]);
        return 2;
    }
    CopyCString(message, messageLen, [NSString stringWithFormat:@"게임 창을 %.0f×%.0f 포인트(1920×1080 픽셀)로 맞췄습니다.", width, height]);
    return 0;
}

static CGImageRef CaptureWindowImage(uint32_t wid) {
    CreateImageFn create = WindowImage();
    if (create == NULL)
        return NULL;
    uint32_t listOption = 8; /* kCGWindowListOptionIncludingWindow */
    uint32_t imageOption = 1 | 8; /* ignore framing | best resolution */
    return create(CGRectNull, listOption, wid, imageOption);
}

static BOOL RowMostlyBlack(const uint8_t *bgr, int width, int y) {
    int dark = 0;
    int count = 0;
    for (int x = 0; x < width; x += 16) {
        const uint8_t *p = bgr + ((y * width + x) * 3);
        uint8_t peak = p[0] > p[1] ? p[0] : p[1];
        if (p[2] > peak)
            peak = p[2];
        if (peak < 18)
            dark++;
        count++;
    }
    return count > 0 && dark * 10 >= count * 9;
}

static BOOL RowCenterBlack(const uint8_t *bgr, int width, int y) {
    int dark = 0;
    int count = 0;
    for (int x = width / 4; x < (width * 3) / 4; x += 16) {
        const uint8_t *p = bgr + ((y * width + x) * 3);
        uint8_t peak = p[0] > p[1] ? p[0] : p[1];
        if (p[2] > peak)
            peak = p[2];
        if (peak < 18)
            dark++;
        count++;
    }
    return count > 0 && dark * 10 >= count * 9;
}

static BOOL RowCenterWhite(const uint8_t *bgr, int width, int y) {
    int white = 0;
    int count = 0;
    for (int x = width / 3; x < (width * 2) / 3; x += 16) {
        const uint8_t *p = bgr + ((y * width + x) * 3);
        if (p[0] > 220 && p[1] > 220 && p[2] > 220)
            white++;
        count++;
    }
    return count > 0 && white * 2 >= count;
}

static BOOL ColMostlyBlack(const uint8_t *bgr, int width, int height, int x) {
    int dark = 0;
    int count = 0;
    for (int y = 0; y < height; y += 16) {
        const uint8_t *p = bgr + ((y * width + x) * 3);
        uint8_t peak = p[0] > p[1] ? p[0] : p[1];
        if (p[2] > peak)
            peak = p[2];
        if (peak < 18)
            dark++;
        count++;
    }
    return count > 0 && dark * 10 >= count * 9;
}

static BOOL RowCenterChrome(const uint8_t *bgr, int width, int y) {
    if (RowCenterWhite(bgr, width, y))
        return YES;
    int chrome = 0;
    int count = 0;
    for (int x = width / 3; x < (width * 2) / 3; x += 16) {
        const uint8_t *p = bgr + ((y * width + x) * 3);
        int b = p[0];
        int g = p[1];
        int r = p[2];
        int peak = b > g ? b : g;
        if (r > peak)
            peak = r;
        int low = b < g ? b : g;
        if (r < low)
            low = r;
        if (peak > 20 && peak < 140 && peak - low < 24)
            chrome++;
        count++;
    }
    return count > 0 && chrome * 2 >= count;
}

static void CropToGameplay(const uint8_t *bgr, int width, int height, int *cropX, int *cropY, int *cropW, int *cropH) {
    int top = 0;
    while (top < height / 5 && RowCenterChrome(bgr, width, top))
        top++;
    *cropX = 0;
    *cropY = top;
    *cropW = width;
    *cropH = height - top;
}

static int PostKey(CGKeyCode code, BOOL keyUp) {
    CGEventSourceRef source = CGEventSourceCreate(kCGEventSourceStateHIDSystemState);
    CGEventRef event = CGEventCreateKeyboardEvent(source, code, !keyUp);
    if (event == NULL) {
        if (source != NULL)
            CFRelease(source);
        return 2;
    }
    CGEventPost(kCGHIDEventTap, event);
    CFRelease(event);
    if (source != NULL)
        CFRelease(source);
    return 0;
}

int mac_find(const char *titleFilter, uint32_t *windowId, int *pid) {
    @autoreleasepool {
        NSString *filter = titleFilter == NULL ? @"" : [NSString stringWithUTF8String:titleFilter];
        WinGeom geom = FindGame(filter);
        if (!geom.valid)
            return 1;
        if (windowId != NULL)
            *windowId = geom.wid;
        if (pid != NULL)
            *pid = geom.pid;
        return 0;
    }
}

int mac_alive(uint32_t windowId) {
    @autoreleasepool {
        return GeomForWindow(windowId).valid ? 1 : 0;
    }
}

int mac_front(uint32_t windowId) {
    @autoreleasepool {
        WinGeom geom = GeomForWindow(windowId);
        if (!geom.valid)
            return 0;
        return FrontPid(geom.pid) ? 1 : 0;
    }
}

int mac_describe(uint32_t windowId, char *buffer, int length) {
    @autoreleasepool {
        WinGeom geom = GeomForWindow(windowId);
        if (!geom.valid) {
            CopyCString(buffer, length, @"창 없음");
            return 1;
        }
        CGFloat scale = ScreenScale();
        NSString *text = [NSString stringWithFormat:@"(%.0f,%.0f) %.0f×%.0fpt %.0f×%.0fpx",
            geom.x, geom.y, geom.w, geom.h, geom.w * scale, geom.h * scale];
        CopyCString(buffer, length, text);
        return 0;
    }
}

int mac_title(uint32_t windowId, char *buffer, int length) {
    @autoreleasepool {
        for (NSDictionary *info in AllWindows()) {
            if ([info[(id)kCGWindowNumber] unsignedIntValue] != windowId)
                continue;
            NSString *title = info[(id)kCGWindowName];
            if (title.length == 0)
                title = info[(id)kCGWindowOwnerName] ?: @"MapleStory Worlds";
            CopyCString(buffer, length, title);
            return 0;
        }
        CopyCString(buffer, length, @"");
        return 1;
    }
}

int mac_fit(uint32_t windowId, char *message, int messageLen) {
    @autoreleasepool {
        WinGeom geom = GeomForWindow(windowId);
        if (!geom.valid) {
            CopyCString(message, messageLen, @"게임 창을 찾지 못해 크기를 맞추지 못했습니다.");
            return 1;
        }
        ActivatePid(geom.pid);
        CGFloat scale = ScreenScale();
        CGFloat titleBar = 32;
        CGFloat wantW = 1920.0 / scale;
        CGFloat wantH = (1080.0 / scale) + titleBar;
        if (fabs(geom.w - wantW) < 6 && fabs(geom.h - wantH) < 6) {
            CopyCString(message, messageLen, [NSString stringWithFormat:@"게임 창은 이미 내용 1920×1080입니다. %.0f×%.0f 포인트.", geom.w, geom.h]);
            return 0;
        }
        return FitAxWindow(geom.pid, wantW, wantH, message, messageLen);
    }
}

int mac_capture(uint32_t windowId, uint8_t *bgr, int capacity, int *outW, int *outH) {
    @autoreleasepool {
        WinGeom geom = GeomForWindow(windowId);
        if (!geom.valid || bgr == NULL)
            return 2;
        CGImageRef image = CaptureWindowImage(windowId);
        if (image == NULL)
            return 2;

        size_t width = CGImageGetWidth(image);
        size_t height = CGImageGetHeight(image);
        if (width == 0 || height == 0 || width > 8192 || height > 8192) {
            CGImageRelease(image);
            return 2;
        }

        size_t fullBytes = width * height * 3;
        uint8_t *full = calloc(1, fullBytes);
        if (full == NULL) {
            CGImageRelease(image);
            return 2;
        }

        size_t bgraBytes = width * height * 4;
        uint8_t *bgra = calloc(1, bgraBytes);
        CGColorSpaceRef space = CGColorSpaceCreateDeviceRGB();
        CGContextRef ctx = CGBitmapContextCreate(bgra, width, height, 8, width * 4, space,
            kCGBitmapByteOrder32Little | kCGImageAlphaPremultipliedFirst);
        if (ctx == NULL) {
            free(full);
            free(bgra);
            CGColorSpaceRelease(space);
            CGImageRelease(image);
            return 2;
        }
        CGContextDrawImage(ctx, CGRectMake(0, 0, width, height), image);
        CGContextRelease(ctx);
        CGColorSpaceRelease(space);
        CGImageRelease(image);

        for (size_t i = 0; i < width * height; i++) {
            full[i * 3] = bgra[i * 4];
            full[i * 3 + 1] = bgra[i * 4 + 1];
            full[i * 3 + 2] = bgra[i * 4 + 2];
        }
        free(bgra);

        int cropX = 0, cropY = 0, cropW = (int)width, cropH = (int)height;
        CropToGameplay(full, (int)width, (int)height, &cropX, &cropY, &cropW, &cropH);
        int needed = cropW * cropH * 3;
        if (outW != NULL)
            *outW = cropW;
        if (outH != NULL)
            *outH = cropH;
        if (capacity < needed) {
            free(full);
            return 1;
        }
        for (int row = 0; row < cropH; row++) {
            memcpy(bgr + (row * cropW * 3), full + (((cropY + row) * (int)width + cropX) * 3), (size_t)cropW * 3);
        }
        free(full);

        FrameMap map = {0};
        map.window = geom;
        map.scale = geom.w > 0 ? (double)width / geom.w : ScreenScale();
        map.cropX = cropX;
        map.cropY = cropY;
        map.cropW = cropW;
        map.cropH = cropH;
        map.fullW = (int)width;
        map.fullH = (int)height;
        map.valid = 1;
        os_unfair_lock_lock(&gLock);
        gMap = map;
        os_unfair_lock_unlock(&gLock);
        return 0;
    }
}

static int Point1920(uint32_t windowId, int x, int y, CGPoint *point) {
    os_unfair_lock_lock(&gLock);
    FrameMap map = gMap;
    os_unfair_lock_unlock(&gLock);
    if (!map.valid || map.window.wid != windowId || map.cropW <= 0 || map.cropH <= 0 || map.scale <= 0)
        return 2;
    WinGeom live = GeomForWindow(windowId);
    if (live.valid)
        map.window = live;
    double px = map.cropX + (x / 1920.0) * map.cropW;
    double py = map.cropY + (y / 1080.0) * map.cropH;
    *point = CGPointMake(map.window.x + px / map.scale, map.window.y + py / map.scale);
    return 0;
}

int mac_activate(uint32_t windowId) {
    @autoreleasepool {
        WinGeom geom = GeomForWindow(windowId);
        if (!geom.valid)
            return 1;
        ActivatePid(geom.pid);
        return 0;
    }
}

int mac_move1920(uint32_t windowId, int x, int y) {
    @autoreleasepool {
        CGPoint point;
        if (Point1920(windowId, x, y, &point) != 0)
            return 2;
        CGEventSourceRef source = CGEventSourceCreate(kCGEventSourceStateHIDSystemState);
        CGEventRef move = CGEventCreateMouseEvent(source, kCGEventMouseMoved, point, kCGMouseButtonLeft);
        if (move != NULL) {
            CGEventPost(kCGHIDEventTap, move);
            CFRelease(move);
        }
        if (source != NULL)
            CFRelease(source);
        return move != NULL ? 0 : 2;
    }
}

// ownerPid > 0이면 그 점을 덮은 맨 위 창이 그 앱일 때만 누른다(다른 앱 창이 덮고 있으면 4).
static int PostLeftClick(CGPoint point, pid_t ownerPid, CGRect ownerRect) {
    if (!PointOnScreen(point)) {
        CopyCString(gBlockReason, sizeof(gBlockReason), @"화면 밖 좌표");
        return 3;
    }
    if (ownerPid > 0 && !PointOwnedByPid(point, ownerPid, ownerRect))
        return 4;
    CGEventSourceRef source = CGEventSourceCreate(kCGEventSourceStateHIDSystemState);
    if (source != NULL)
        CGEventSourceSetLocalEventsSuppressionInterval(source, 0);
    CGWarpMouseCursorPosition(point);
    CGEventRef move = CGEventCreateMouseEvent(source, kCGEventMouseMoved, point, kCGMouseButtonLeft);
    CGEventRef down = CGEventCreateMouseEvent(source, kCGEventLeftMouseDown, point, kCGMouseButtonLeft);
    CGEventRef up = CGEventCreateMouseEvent(source, kCGEventLeftMouseUp, point, kCGMouseButtonLeft);
    int posted = down != NULL && up != NULL;
    if (move != NULL) {
        CGEventPost(kCGHIDEventTap, move);
        CFRelease(move);
        [NSThread sleepForTimeInterval:0.03];
    }
    if (down != NULL) {
        CGEventPost(kCGHIDEventTap, down);
        CFRelease(down);
        [NSThread sleepForTimeInterval:0.05];
    }
    if (up != NULL) {
        CGEventPost(kCGHIDEventTap, up);
        CFRelease(up);
    }
    if (source != NULL)
        CFRelease(source);
    return posted ? 0 : 2;
}

int mac_click1920(uint32_t windowId, int x, int y) {
    @autoreleasepool {
        gBlockReason[0] = 0;
        CGPoint point;
        if (Point1920(windowId, x, y, &point) != 0) {
            CopyCString(gBlockReason, sizeof(gBlockReason), @"좌표를 구하지 못함(화면 캡처 전)");
            return 2;
        }
        WinGeom geom = GeomForWindow(windowId);
        if (!geom.valid) {
            CopyCString(gBlockReason, sizeof(gBlockReason), @"게임 창 위치를 읽지 못함");
            return 2;
        }
        return PostLeftClick(point, geom.pid, CGRectMake(geom.x, geom.y, geom.w, geom.h));
    }
}

// 시험용(입력 없음): 1920 좌표 (x,y)를 누르면 게임 창에 닿는지. 1 닿음, 0 다른 창이 덮음, -1 좌표 못 구함.
int mac_click_allowed(uint32_t windowId, int x, int y) {
    @autoreleasepool {
        CGPoint point;
        if (Point1920(windowId, x, y, &point) != 0)
            return -1;
        WinGeom geom = GeomForWindow(windowId);
        if (!geom.valid || !PointOnScreen(point))
            return -1;
        return PointOwnedByPid(point, geom.pid, CGRectMake(geom.x, geom.y, geom.w, geom.h)) ? 1 : 0;
    }
}

int mac_map_point(uint32_t windowId, int x, int y, double *screenX, double *screenY) {
    @autoreleasepool {
        CGPoint point;
        if (Point1920(windowId, x, y, &point) != 0)
            return 2;
        if (screenX != NULL)
            *screenX = point.x;
        if (screenY != NULL)
            *screenY = point.y;
        return PointOnScreen(point) ? 0 : 3;
    }
}

int mac_selftest_click_place(void) {
    @autoreleasepool {
        WinGeom listed = {0};
        listed.valid = 1;
        listed.wid = 1;
        listed.pid = 1;
        listed.x = -941;
        listed.y = -485;
        listed.w = 960;
        listed.h = 572;
        WinGeom visible = listed;
        visible.x = 6;
        visible.y = 64;
        WinGeom chosen = PreferVisible(listed, visible);
        if (fabs(chosen.x - 6) > 1 || fabs(chosen.y - 64) > 1)
            return 1;
        CGPoint inside = CGPointMake(chosen.x + 100, chosen.y + 80);
        return PointOnScreen(inside) ? 0 : 2;
    }
}

int mac_click_titlebar(uint32_t windowId) {
    @autoreleasepool {
        WinGeom geom = GeomForWindow(windowId);
        if (!geom.valid)
            return 1;
        ActivatePid(geom.pid);
        CGPoint point = CGPointMake(geom.x + geom.w * 0.5, geom.y + 12);
        return PostLeftClick(point, geom.pid, CGRectMake(geom.x, geom.y, geom.w, geom.h));
    }
}

int mac_key(int keyCode, int keyUp) {
    @autoreleasepool {
        if (keyCode < 0 || keyCode > 127)
            return 2;
        return PostKey((CGKeyCode)keyCode, keyUp != 0);
    }
}

static atomic_int gF11Pulse;
static atomic_int gEndPulse;
static CFMachPortRef gHotkeyTap;

static CGEventRef HotkeyTapCallback(CGEventTapProxy proxy, CGEventType type, CGEventRef event, void *userInfo) {
    (void)proxy;
    (void)userInfo;
    if (type == kCGEventTapDisabledByTimeout || type == kCGEventTapDisabledByUserInput) {
        if (gHotkeyTap != NULL)
            CGEventTapEnable(gHotkeyTap, true);
        return event;
    }
    if (type != kCGEventKeyDown)
        return event;
    CGKeyCode code = (CGKeyCode)CGEventGetIntegerValueField(event, kCGKeyboardEventKeycode);
    if (code == (CGKeyCode)kVK_F11)
        atomic_store(&gF11Pulse, 1);
    else if (code == (CGKeyCode)kVK_End)
        atomic_store(&gEndPulse, 1);
    return event;
}

static void *HotkeyRunLoop(void *unused) {
    (void)unused;
    CGEventMask mask = CGEventMaskBit(kCGEventKeyDown);
    gHotkeyTap = CGEventTapCreate(kCGSessionEventTap, kCGHeadInsertEventTap, kCGEventTapOptionListenOnly, mask, HotkeyTapCallback, NULL);
    if (gHotkeyTap == NULL) {
        fprintf(stderr, "F11 이벤트 탭을 열지 못했습니다.\n");
        return NULL;
    }
    CFRunLoopSourceRef source = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, gHotkeyTap, 0);
    CFRunLoopAddSource(CFRunLoopGetCurrent(), source, kCFRunLoopCommonModes);
    CGEventTapEnable(gHotkeyTap, true);
    CFRelease(source);
    CFRunLoopRun();
    return NULL;
}

static void EnsureHotkeyTap(void) {
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        pthread_t thread;
        pthread_create(&thread, NULL, HotkeyRunLoop, NULL);
        pthread_detach(thread);
    });
}

int mac_key_down(int keyCode) {
    if (keyCode < 0 || keyCode > 127)
        return 0;
    EnsureHotkeyTap();
    int pulsed = 0;
    if (keyCode == kVK_F11)
        pulsed = atomic_exchange(&gF11Pulse, 0);
    else if (keyCode == kVK_End)
        pulsed = atomic_exchange(&gEndPulse, 0);
    if (pulsed)
        return 1;
    return CGEventSourceKeyState(kCGEventSourceStateHIDSystemState, (CGKeyCode)keyCode) ? 1 : 0;
}

int mac_english(char *message, int messageLen) {
    @autoreleasepool {
        CFArrayRef list = TISCreateInputSourceList(NULL, false);
        if (list == NULL) {
            CopyCString(message, messageLen, @"영문 입력기를 찾지 못했습니다.");
            return 1;
        }
        TISInputSourceRef current = TISCopyCurrentKeyboardInputSource();
        NSString *currentId = current == NULL ? nil : (__bridge NSString *)TISGetInputSourceProperty(current, kTISPropertyInputSourceID);
        if (current != NULL)
            CFRelease(current);
        // 이 프로세스가 읽는 현재 입력 소스 값은 오래된 값일 수 있다. ABC라고 읽혀도 건너뛰지 않고 늘 ABC를 고른다.
        (void)currentId;
        TISInputSourceRef chosen = NULL;
        CFIndex count = CFArrayGetCount(list);
        for (CFIndex i = 0; i < count; i++) {
            TISInputSourceRef source = (TISInputSourceRef)CFArrayGetValueAtIndex(list, i);
            NSString *sid = (__bridge NSString *)TISGetInputSourceProperty(source, kTISPropertyInputSourceID);
            if ([sid isEqualToString:@"com.apple.keylayout.ABC"] || [sid isEqualToString:@"com.apple.keylayout.US"]) {
                chosen = source;
                break;
            }
        }
        OSStatus status = chosen == NULL ? -1 : TISSelectInputSource(chosen);
        CFRelease(list);
        if (status != noErr) {
            CopyCString(message, messageLen, @"ABC 입력기가 없습니다.");
            return 1;
        }
        CopyCString(message, messageLen, @"영문");
        return 0;
    }
}

int mac_hangul(char *message, int messageLen) {
    @autoreleasepool {
        CFArrayRef list = TISCreateInputSourceList(NULL, false);
        if (list == NULL) {
            CopyCString(message, messageLen, @"한글 입력기를 찾지 못했습니다.");
            return 1;
        }
        TISInputSourceRef chosen = NULL;
        CFIndex count = CFArrayGetCount(list);
        for (CFIndex i = 0; i < count; i++) {
            TISInputSourceRef source = (TISInputSourceRef)CFArrayGetValueAtIndex(list, i);
            NSString *sid = (__bridge NSString *)TISGetInputSourceProperty(source, kTISPropertyInputSourceID);
            if ([sid isEqualToString:@"com.apple.inputmethod.Korean.2SetKorean"] || [sid containsString:@"Korean.2Set"]) {
                chosen = source;
                break;
            }
        }
        OSStatus status = chosen == NULL ? -1 : TISSelectInputSource(chosen);
        CFRelease(list);
        if (status != noErr) {
            CopyCString(message, messageLen, @"두벌식 한글 입력기가 없습니다. 시스템 설정 > 키보드 > 입력 소스에 한국어를 추가하세요.");
            return 1;
        }
        // 전환이 늦으면 첫 글자가 영문이나 빈 ㅁ으로 들어간다. 두벌식이 실제로 잡힐 때까지 본다.
        for (int i = 0; i < 12; i++) {
            TISInputSourceRef current = TISCopyCurrentKeyboardInputSource();
            NSString *sid = current == NULL ? nil : (__bridge NSString *)TISGetInputSourceProperty(current, kTISPropertyInputSourceID);
            if (current != NULL)
                CFRelease(current);
            if ([sid containsString:@"Korean.2Set"]) {
                CopyCString(message, messageLen, @"한글 두벌식");
                return 0;
            }
            [NSThread sleepForTimeInterval:0.04];
        }
        CopyCString(message, messageLen, @"두벌식으로 바뀌지 않았습니다.");
        return 1;
    }
}

static void PostKeyFlags(CGKeyCode code, BOOL keyUp, CGEventFlags flags) {
    CGEventSourceRef source = CGEventSourceCreate(kCGEventSourceStateHIDSystemState);
    CGEventRef event = CGEventCreateKeyboardEvent(source, code, !keyUp);
    if (event != NULL) {
        CGEventSetFlags(event, flags);
        CGEventPost(kCGHIDEventTap, event);
        CFRelease(event);
    }
    if (source != NULL)
        CFRelease(source);
}

// 12/5 21:25, 12/6 00:12: mac_hangul(TISSelectInputSource)이 "두벌식"이라고 답했는데 게임 칸에는 영문 자판 글자가 들어갔다.
// 입력기를 거치지 않도록 답을 클립보드에 넣고 Cmd+V로 붙여 넣는다.
// 클립보드는 쓰기만 한다. macOS 26은 프로그램이 일반 클립보드를 "읽으면" 붙여넣기 허용을 묻는 창을 띄운다
// (NSPasteboard.h: General pasteboard는 기본이 programmatic access 때 묻기). 그래서 원래 내용을 저장·복원하지 않는다.
// 무인 실행 뒤 클립보드에는 마지막 답이 남는다.
// (12/6 시험: 프로그램이 보낸 Ctrl+Space는 맥 입력 소스 단축키로 먹지 않았다. 그래서 단축키 전환은 쓰지 않는다.)
int mac_paste_text(const char *utf8) {
    @autoreleasepool {
        if (utf8 == NULL)
            return 2;
        NSString *text = [NSString stringWithUTF8String:utf8];
        if (text.length == 0)
            return 2;
        NSPasteboard *board = NSPasteboard.generalPasteboard;
        [board clearContents];
        if (![board setString:text forType:NSPasteboardTypeString])
            return 3;
        [NSThread sleepForTimeInterval:0.05];
        PostKeyFlags(kVK_Command, NO, kCGEventFlagMaskCommand);
        [NSThread sleepForTimeInterval:0.04];
        PostKeyFlags(kVK_ANSI_V, NO, kCGEventFlagMaskCommand);
        [NSThread sleepForTimeInterval:0.07];
        PostKeyFlags(kVK_ANSI_V, YES, kCGEventFlagMaskCommand);
        [NSThread sleepForTimeInterval:0.04];
        PostKeyFlags(kVK_Command, YES, 0);
        [NSThread sleepForTimeInterval:0.15];
        return 0;
    }
}

// 눌린 채 남았을 수 있는 수정키(Cmd·Shift·Ctrl·Option)를 모두 뗀다. 봇이 붙여넣기(Cmd+V) 중에 죽으면 Cmd가
// 눌린 상태로 남아 이후 Q(ㅂ)가 Cmd+Q로 게임을 끌 수 있다. 시작할 때와 글자 치기 전에 부른다. 떼기만 하므로 해가 없다.
// 마지막으로 클릭을 막은 까닭(덮은 창 주인·이름·층). 막지 않았으면 빈 글자.
int mac_block_reason(char *buffer, int length) {
    @autoreleasepool {
        CopyCString(buffer, length, [NSString stringWithUTF8String:gBlockReason] ?: @"");
        return 0;
    }
}

// 시험용(입력 없음): 접근성이 본 키보드 초점 앱 pid. 모르면 0.
int mac_focused_pid(void) {
    @autoreleasepool {
        return AxFocusedPid();
    }
}

void mac_release_modifiers(void) {
    @autoreleasepool {
        CGKeyCode keys[] = {kVK_Command, kVK_RightCommand, kVK_Shift, kVK_RightShift, kVK_Control, kVK_RightControl, kVK_Option, kVK_RightOption};
        for (size_t i = 0; i < sizeof(keys) / sizeof(keys[0]); i++)
            PostKeyFlags(keys[i], YES, 0);
    }
}

int mac_commit_hangul(void) {
    @autoreleasepool {
        int down = PostKey(kVK_RightArrow, NO);
        [NSThread sleepForTimeInterval:0.06];
        int up = PostKey(kVK_RightArrow, YES);
        return down == 0 && up == 0 ? 0 : 2;
    }
}

int mac_type_unichar(uint32_t windowId, unsigned short ch) {
    @autoreleasepool {
        if (ch < 0xAC00 || ch > 0xD7A3)
            return 2;
        WinGeom geom = GeomForWindow(windowId);
        if (!geom.valid)
            return 1;
        // 영문 자판이 두벌식 키를 영어로 바꾸지 못하게, 완성된 한글을 그대로 넣는다.
        // F18은 자체 글자가 없어서 유니코드가 무시돼도 영문이 나가지 않는다.
        CGEventSourceRef source = CGEventSourceCreate(kCGEventSourceStatePrivate);
        CGEventRef down = CGEventCreateKeyboardEvent(source, (CGKeyCode)0x4F, true);
        CGEventRef up = CGEventCreateKeyboardEvent(source, (CGKeyCode)0x4F, false);
        if (down == NULL || up == NULL) {
            if (down != NULL)
                CFRelease(down);
            if (up != NULL)
                CFRelease(up);
            if (source != NULL)
                CFRelease(source);
            return 2;
        }
        UniChar text = (UniChar)ch;
        CGEventKeyboardSetUnicodeString(down, 1, &text);
        CGEventKeyboardSetUnicodeString(up, 1, &text);
        CGEventPostToPid(geom.pid, down);
        [NSThread sleepForTimeInterval:0.04];
        CGEventPostToPid(geom.pid, up);
        CFRelease(down);
        CFRelease(up);
        if (source != NULL)
            CFRelease(source);
        return 0;
    }
}

void mac_beep(void) {
    AudioServicesPlayAlertSound(kSystemSoundID_UserPreferredAlert);
}
