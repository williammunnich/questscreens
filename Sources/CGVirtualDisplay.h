/**
 * @file CGVirtualDisplay.h
 * Declarations of Apple's PRIVATE CoreGraphics classes for virtual displays (displays that do
 * not exist physically; macOS treats them like real monitors). The classes are present in
 * CoreGraphics (checked on macOS 27, 2026-11-27) but have no public header, so they are
 * declared here, the same way open-source tools such as DeskPad do. VirtualDisplay.swift uses
 * them; build.sh passes this file to swiftc with -import-objc-header.
 *
 * Private API: Apple may change or remove it in a macOS update; VirtualDisplay.swift then fails
 * and Quest Screens falls back to capturing the window directly.
 *
 * Project: Quest Screens
 * @author Claude (Anthropic), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
#import <Foundation/Foundation.h>
#import <CoreGraphics/CoreGraphics.h>

/** What the display is: name, maximum size, physical size, ids. */
@interface CGVirtualDisplayDescriptor : NSObject
@property (retain, nonatomic) dispatch_queue_t queue;
@property (retain, nonatomic) NSString *name;
@property (nonatomic) unsigned int maxPixelsHigh;
@property (nonatomic) unsigned int maxPixelsWide;
@property (nonatomic) CGSize sizeInMillimeters;
@property (nonatomic) unsigned int serialNum;
@property (nonatomic) unsigned int productID;
@property (nonatomic) unsigned int vendorID;
@property (copy, nonatomic) void (^terminationHandler)(id, id);
@end

/** One resolution the display offers. */
@interface CGVirtualDisplayMode : NSObject
- (instancetype)initWithWidth:(unsigned int)width height:(unsigned int)height refreshRate:(double)refreshRate;
@end

/** The display's modes and whether it is Retina (hiDPI). */
@interface CGVirtualDisplaySettings : NSObject
@property (nonatomic) unsigned int hiDPI;
@property (retain, nonatomic) NSArray<CGVirtualDisplayMode *> *modes;
@end

/** The virtual display itself; it exists as long as this object is alive. */
@interface CGVirtualDisplay : NSObject
@property (readonly, nonatomic) CGDirectDisplayID displayID;
- (instancetype)initWithDescriptor:(CGVirtualDisplayDescriptor *)descriptor;
- (BOOL)applySettings:(CGVirtualDisplaySettings *)settings;
@end
