#pragma once

#include <ntddk.h>

#define APP_ROUTE_MAGIC 0x54525041UL
#define APP_ROUTE_ABI_VERSION 1U
#define APP_ROUTE_DEVICE_TYPE FILE_DEVICE_NETWORK
#define IOCTL_APP_ROUTE_VERSION CTL_CODE(APP_ROUTE_DEVICE_TYPE, 0x800, METHOD_BUFFERED, FILE_READ_ACCESS)
#define IOCTL_APP_ROUTE_CONFIG CTL_CODE(APP_ROUTE_DEVICE_TYPE, 0x801, METHOD_BUFFERED, FILE_WRITE_ACCESS)
#define IOCTL_APP_ROUTE_SNAPSHOT CTL_CODE(APP_ROUTE_DEVICE_TYPE, 0x802, METHOD_BUFFERED, FILE_WRITE_ACCESS)
#define IOCTL_APP_ROUTE_SET_RULES CTL_CODE(APP_ROUTE_DEVICE_TYPE, 0x803, METHOD_BUFFERED, FILE_WRITE_ACCESS)
#define IOCTL_APP_ROUTE_CLEAR CTL_CODE(APP_ROUTE_DEVICE_TYPE, 0x804, METHOD_BUFFERED, FILE_WRITE_ACCESS)
#define IOCTL_APP_ROUTE_STATUS CTL_CODE(APP_ROUTE_DEVICE_TYPE, 0x805, METHOD_BUFFERED, FILE_READ_ACCESS)
#define IOCTL_APP_ROUTE_REGISTER_RELAY CTL_CODE(APP_ROUTE_DEVICE_TYPE, 0x806, METHOD_BUFFERED, FILE_WRITE_ACCESS)
#define IOCTL_APP_ROUTE_HEARTBEAT CTL_CODE(APP_ROUTE_DEVICE_TYPE, 0x807, METHOD_BUFFERED, FILE_WRITE_ACCESS)
#define APP_ROUTE_SNAPSHOT_VERSION 2U
#define APP_ROUTE_RULES_VERSION 3U
#define APP_ROUTE_STATUS_VERSION 2U
#define APP_ROUTE_RELAY_VERSION 1U
#define APP_ROUTE_MIN_WATCHDOG_MS 1000U
#define APP_ROUTE_MAX_WATCHDOG_MS 60000U
#define APP_ROUTE_MAX_ROUTES 4096U
#define APP_ROUTE_MAX_RULE_PATH_CHARS 1024U
#define APP_ROUTE_INITIAL_CAPACITY 64U
#define APP_ROUTE_HARD_MAX_SLOTS 16384U
#define APP_ROUTE_CONFIG_INCLUDE_CHILDREN 0x00000001UL

enum APP_ROUTE_MODE : UINT16
{
    AppRouteBlock = 1,
    AppRouteProxy = 2
};

#pragma pack(push, 1)
struct APP_ROUTE_VERSION_REPLY
{
    UINT32 Magic;
    UINT16 Version;
    UINT16 Size;
};

struct APP_ROUTE_CONFIG_REQUEST
{
    UINT32 Magic;
    UINT16 Version;
    UINT16 Size;
    UINT64 Generation;
    GUID RuleId;
    GUID ProxyId;
    UINT32 TargetPid;
    UINT32 RelayPid;
    INT64 TargetCreationTime;
    INT64 RelayCreationTime;
    UINT16 RelayPort;
    UINT16 Mode;
    UINT32 Reserved;
};

struct APP_ROUTE_SNAPSHOT_HEADER
{
    UINT32 Magic;
    UINT16 Version;
    UINT16 Size;
    UINT64 Generation;
    UINT16 Count;
    UINT16 Reserved0;
    UINT32 Reserved1;
};

struct APP_ROUTE_CONFIG_ENTRY
{
    GUID RuleId;
    GUID ProxyId;
    UINT32 TargetPid;
    UINT32 RelayPid;
    INT64 TargetCreationTime;
    INT64 RelayCreationTime;
    UINT16 RelayPort;
    UINT16 Mode;
    UINT32 Reserved;
};

struct APP_ROUTE_RULES_HEADER
{
    UINT32 Magic;
    UINT16 Version;
    UINT16 Size;
    UINT64 Generation;
    UINT16 Count;
    UINT16 Reserved0;
    UINT32 Reserved1;
};

struct APP_ROUTE_RULE_ENTRY
{
    GUID RuleId;
    GUID ProxyId;
    UINT32 Priority;
    UINT32 RelayPid;
    INT64 RelayCreationTime;
    UINT16 RelayPort;
    UINT16 Mode;
    UINT32 Flags;
    UINT32 PathCharLength;
    UINT32 Reserved;
};

struct APP_ROUTE_RELAY_REGISTER_REQUEST
{
    UINT32 Magic;
    UINT16 Version;
    UINT16 Size;
    UINT32 RelayPid;
    UINT16 RelayPort;
    UINT16 Reserved0;
    INT64 RelayCreationTime;
    UINT32 TimeoutMs;
    UINT32 Reserved1;
    UINT64 Generation;
};

struct APP_ROUTE_HEARTBEAT_REQUEST
{
    UINT32 Magic;
    UINT16 Version;
    UINT16 Size;
    UINT32 RelayPid;
    UINT32 Reserved;
    INT64 RelayCreationTime;
};

struct APP_ROUTE_STATUS_REPLY
{
    UINT32 Magic;
    UINT16 Version;
    UINT16 Size;
    UINT64 Generation;
    UINT32 LiveRoutes;
    UINT32 Rules;
    UINT64 TrackedFlows;
    UINT64 AbortedFlows;
    UINT64 UntrackedFlows;
    UINT64 KernelMatches;
    UINT64 WatchdogTimeouts;
    UINT64 RelayRevocations;
    UINT32 RelayHealthy;
    UINT32 Reserved;
};

struct APP_ROUTE_REDIRECT_CONTEXT
{
    UINT32 Magic;
    UINT16 Version;
    UINT16 Size;
    UINT64 Generation;
    UINT64 ConnectionId;
    UINT32 ProcessId;
    UINT16 AddressFamily;
    UINT16 DestinationPortNetwork;
    INT64 ProcessCreationTime;
    GUID RuleId;
    GUID ProxyId;
    UCHAR DestinationAddress[16];
    UINT32 ScopeId;
    UINT32 Reserved;
};
#pragma pack(pop)

static_assert(sizeof(APP_ROUTE_VERSION_REPLY) == 8);
static_assert(sizeof(APP_ROUTE_CONFIG_REQUEST) == 80);
static_assert(sizeof(APP_ROUTE_SNAPSHOT_HEADER) == 24);
static_assert(sizeof(APP_ROUTE_CONFIG_ENTRY) == 64);
static_assert(sizeof(APP_ROUTE_RULES_HEADER) == 24);
static_assert(sizeof(APP_ROUTE_RULE_ENTRY) == 64);
static_assert(sizeof(APP_ROUTE_RELAY_REGISTER_REQUEST) == 40);
static_assert(sizeof(APP_ROUTE_HEARTBEAT_REQUEST) == 24);
static_assert(sizeof(APP_ROUTE_STATUS_REPLY) == 80);
static_assert(sizeof(APP_ROUTE_REDIRECT_CONTEXT) == 96);
static_assert(FIELD_OFFSET(APP_ROUTE_REDIRECT_CONTEXT, DestinationAddress) == 72);
