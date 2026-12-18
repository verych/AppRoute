#include <ntifs.h>
#define NDIS630 1
#include <ndis.h>
#include <initguid.h>
#include <fwpsk.h>
#include <fwpmk.h>
#include <wdmsec.h>
#include <ws2def.h>
#include <ws2ipdef.h>
#include "DriverAbi.h"

namespace
{
constexpr ULONG PoolTag = 'rRpA';
constexpr UINT8 TcpProtocol = 6;
constexpr UINT32 RpcAuthnWinnt = 10;
constexpr UINT32 MaxTrackedFlows = 65536U;

static_assert(sizeof(FWPM_PROVIDER0) == 64);
static_assert(sizeof(FWPM_SUBLAYER0) == 72);
static_assert(sizeof(FWPM_FILTER_CONDITION0) == 40);
static_assert(sizeof(FWPM_FILTER0) == 200);
static_assert(FIELD_OFFSET(FWPM_FILTER0, rawContext) == 152);
static_assert(FIELD_OFFSET(FWPM_FILTER0, filterId) == 176);

const GUID DeviceClass = { 0x6691eb26, 0x3f3c, 0x4ab8, { 0x8c, 0x6a, 0x9a, 0x35, 0xe7, 0x74, 0x72, 0x29 } };
const GUID ProviderKey = { 0xc36d96a3, 0xc9a9, 0x4c32, { 0x9d, 0x90, 0xa2, 0x98, 0xf0, 0x23, 0x61, 0xd4 } };
const GUID SublayerKey = { 0x2207d920, 0x4a13, 0x4b9e, { 0x9b, 0x28, 0x2d, 0x58, 0x20, 0xc4, 0x73, 0x7a } };
const GUID CalloutV4Key = { 0x283a89d7, 0x28e2, 0x49cc, { 0xb5, 0xb7, 0xdb, 0xa6, 0xbd, 0xae, 0x17, 0x04 } };
const GUID CalloutV6Key = { 0xa7fb7e16, 0x00b9, 0x4ac6, { 0x88, 0xfd, 0x74, 0x53, 0x56, 0xa4, 0xa8, 0xf3 } };
const GUID AuthV4Key = { 0x64815b4e, 0x5d1f, 0x4fbe, { 0x85, 0x66, 0x0d, 0x90, 0x60, 0x43, 0x8c, 0x5a } };
const GUID AuthV6Key = { 0x950b491f, 0x60e5, 0x4e6d, { 0xa3, 0xda, 0x12, 0x91, 0xf4, 0x97, 0x42, 0x8b } };
const GUID FlowV4Key = { 0x5c3e1a90, 0x11c2, 0x4d34, { 0x9f, 0x21, 0x3b, 0x42, 0x19, 0x8e, 0x7a, 0x11 } };
const GUID FlowV6Key = { 0x8d4b2f01, 0x77e3, 0x4a19, { 0x8a, 0x55, 0x6c, 0x73, 0x28, 0x9f, 0x4b, 0x22 } };

WCHAR ProviderName[] = L"AppRoute laboratory provider";
WCHAR SublayerName[] = L"AppRoute laboratory sublayer";
WCHAR CalloutV4Name[] = L"AppRoute IPv4 connect redirect";
WCHAR CalloutV6Name[] = L"AppRoute IPv6 connect redirect";
WCHAR FilterV4Name[] = L"AppRoute IPv4 redirect filter";
WCHAR FilterV6Name[] = L"AppRoute IPv6 redirect filter";
WCHAR AuthV4Name[] = L"AppRoute IPv4 authorization";
WCHAR AuthV6Name[] = L"AppRoute IPv6 authorization";
WCHAR AuthFilterV4Name[] = L"AppRoute IPv4 authorization filter";
WCHAR AuthFilterV6Name[] = L"AppRoute IPv6 authorization filter";
WCHAR FlowV4Name[] = L"AppRoute IPv4 flow established";
WCHAR FlowV6Name[] = L"AppRoute IPv6 flow established";
WCHAR FlowFilterV4Name[] = L"AppRoute IPv4 flow filter";
WCHAR FlowFilterV6Name[] = L"AppRoute IPv6 flow filter";

enum class CalloutKind
{
    Redirect,
    Authorization,
    FlowEstablished
};

struct FLOW_ENTRY
{
    LIST_ENTRY Link;
    UINT64 FlowId;
    UINT64 Generation;
    GUID RuleId;
    GUID ProxyId;
    UINT32 Pid;
    UINT32 RelayPid;
    INT64 RelayCreationTime;
    UINT32 CalloutId;
    UINT16 LayerId;
    UINT16 RelayPort;
    UINT16 Mode;
    bool WasManaged;
    bool InList;
    bool Aborted;
    bool ContextRemoved;
};

struct ConfigSlot
{
    APP_ROUTE_CONFIG_REQUEST Config;
    UINT32 RulePriority;
    bool TargetAlive;
    bool RelayAlive;
    bool Inherited;
    bool KernelMatched;
};

struct RuleEntry
{
    GUID RuleId;
    GUID ProxyId;
    UINT32 Priority;
    UINT32 RelayPid;
    INT64 RelayCreationTime;
    UINT16 RelayPort;
    UINT16 Mode;
    UINT32 Flags;
    volatile LONG RelayAlive;
    UNICODE_STRING NtPath;
};

struct RuleTableBlock
{
    RuleEntry* Entries;
    WCHAR* Strings;
    UINT32 Count;
    UINT64 Generation;
};

struct RelayWatchdogState
{
    bool Active;
    bool TimedOut;
    PFILE_OBJECT OwnerFileObject;
    UINT32 RelayPid;
    INT64 RelayCreationTime;
    UINT16 RelayPort;
    UINT32 TimeoutMs;
    UINT64 LastHeartbeatTickMs;
};

PDEVICE_OBJECT ControlDevice = nullptr;
HANDLE Engine = nullptr;
HANDLE RedirectHandle = nullptr;
UINT32 CalloutV4Id = 0;
UINT32 CalloutV6Id = 0;
UINT32 AuthV4Id = 0;
UINT32 AuthV6Id = 0;
UINT32 FlowV4Id = 0;
UINT32 FlowV6Id = 0;
bool SymbolicLinkCreated = false;
bool ProcessCallbackRegistered = false;
bool RulesLockInitialized = false;

ERESOURCE RulesLock;
KSPIN_LOCK ConfigLock;
KSPIN_LOCK FlowLock;
LIST_ENTRY ActiveFlows;
KEVENT NoFlowContextsEvent;
KEVENT WatchdogStopEvent;
PETHREAD WatchdogThreadObject = nullptr;

volatile LONG Unloading = 0;
volatile LONG ActiveFlowContextCount = 0;

ConfigSlot* ConfigSlots = nullptr;
UINT32 ConfigCapacity = 0;
UINT32 ConfigCount = 0;
UINT64 CurrentGeneration = 0;
RuleTableBlock* ActiveRules = nullptr;
RelayWatchdogState RelayWatchdog = {};

volatile LONG64 NextConnectionId = 0;
volatile LONG64 TrackedFlowsCount = 0;
volatile LONG64 AbortedFlowsCount = 0;
volatile LONG64 UntrackedFlowsCount = 0;
volatile LONG64 KernelMatchesCount = 0;
volatile LONG64 WatchdogTimeoutsCount = 0;
volatile LONG64 RelayRevocationsCount = 0;

UINT64 NowMs()
{
    return KeQueryUnbiasedInterruptTime() / 10000ULL;
}

void FreeRuleTable(RuleTableBlock* table)
{
    if (table == nullptr) return;
    if (table->Strings != nullptr) ExFreePoolWithTag(table->Strings, PoolTag);
    if (table->Entries != nullptr) ExFreePoolWithTag(table->Entries, PoolTag);
    ExFreePoolWithTag(table, PoolTag);
}

ConfigSlot* AllocateSlots(UINT32 capacity)
{
    if (capacity == 0 || capacity > APP_ROUTE_HARD_MAX_SLOTS) return nullptr;
    const SIZE_T bytes = static_cast<SIZE_T>(capacity) * sizeof(ConfigSlot);
    return static_cast<ConfigSlot*>(ExAllocatePool2(POOL_FLAG_NON_PAGED, bytes, PoolTag));
}

void Block(FWPS_CLASSIFY_OUT0* result)
{
    result->actionType = FWP_ACTION_BLOCK;
    result->rights &= ~FWPS_RIGHT_ACTION_WRITE;
}

bool IsZeroGuid(const GUID& value)
{
    const GUID zero = {};
    return RtlEqualMemory(&value, &zero, sizeof(GUID)) != FALSE;
}

NTSTATUS ValidateProcess(UINT32 pid, INT64 expectedCreationTime)
{
    PEPROCESS process = nullptr;
    const NTSTATUS status = PsLookupProcessByProcessId(ULongToHandle(pid), &process);
    if (!NT_SUCCESS(status)) return status;
    const bool matches = static_cast<INT64>(PsGetProcessCreateTimeQuadPart(process)) == expectedCreationTime &&
        PsGetProcessExitStatus(process) == STATUS_PENDING;
    ObDereferenceObject(process);
    return matches ? STATUS_SUCCESS : STATUS_INVALID_PARAMETER;
}

UINT32 LookupRulePriorityLocked(const GUID& ruleId)
{
    if (ActiveRules == nullptr) return 0xFFFFFFFFU;
    for (UINT32 i = 0; i < ActiveRules->Count; ++i)
    {
        if (RtlEqualMemory(&ActiveRules->Entries[i].RuleId, &ruleId, sizeof(GUID)) != FALSE)
            return ActiveRules->Entries[i].Priority;
    }
    return 0xFFFFFFFFU;
}

bool IsFlowIncompatibleLocked(const FLOW_ENTRY& entry)
{
    const ConfigSlot* matched = nullptr;
    for (UINT32 i = 0; i < ConfigCount; ++i)
    {
        if (ConfigSlots[i].TargetAlive && ConfigSlots[i].Config.TargetPid == entry.Pid)
        {
            matched = &ConfigSlots[i];
            break;
        }
    }

    if (matched == nullptr)
    {
        return entry.WasManaged;
    }

    if (!entry.WasManaged) return true;
    if (matched->Config.Mode == AppRouteBlock || !matched->RelayAlive) return true;

    return matched->Config.Mode != entry.Mode ||
        RtlEqualMemory(&matched->Config.RuleId, &entry.RuleId, sizeof(GUID)) == FALSE ||
        RtlEqualMemory(&matched->Config.ProxyId, &entry.ProxyId, sizeof(GUID)) == FALSE ||
        matched->Config.RelayPid != entry.RelayPid ||
        matched->Config.RelayCreationTime != entry.RelayCreationTime ||
        matched->Config.RelayPort != entry.RelayPort;
}

void AbortIncompatibleFlows()
{
    constexpr UINT32 BatchLimit = 64U;
    UINT64 batch[BatchLimit];
    for (;;)
    {
        UINT32 count = 0;
        KIRQL configIrql;
        KIRQL flowIrql;
        KeAcquireSpinLock(&ConfigLock, &configIrql);
        KeAcquireSpinLock(&FlowLock, &flowIrql);

        for (PLIST_ENTRY link = ActiveFlows.Flink; link != &ActiveFlows; link = link->Flink)
        {
            auto* entry = CONTAINING_RECORD(link, FLOW_ENTRY, Link);
            if (!entry->Aborted && IsFlowIncompatibleLocked(*entry))
            {
                entry->Aborted = true;
                batch[count++] = entry->FlowId;
                if (count == BatchLimit) break;
            }
        }

        KeReleaseSpinLock(&FlowLock, flowIrql);
        KeReleaseSpinLock(&ConfigLock, configIrql);

        for (UINT32 i = 0; i < count; ++i)
        {
            if (NT_SUCCESS(FwpsFlowAbort0(batch[i])))
            {
                InterlockedIncrement64(&AbortedFlowsCount);
            }
        }

        if (count < BatchLimit) break;
    }
}

void ProcessNotify(PEPROCESS process, HANDLE processId, PPS_CREATE_NOTIFY_INFO creationInfo)
{
    if (creationInfo != nullptr)
    {
        if (InterlockedCompareExchange(&Unloading, 0, 0) != 0) return;

        PUNICODE_STRING locatedImageName = nullptr;
        PCUNICODE_STRING imageName = nullptr;
        if (NT_SUCCESS(SeLocateProcessImageName(process, &locatedImageName)) &&
            locatedImageName != nullptr && locatedImageName->Length > 0)
        {
            imageName = locatedImageName;
        }
        else if (creationInfo->FileOpenNameAvailable && creationInfo->ImageFileName != nullptr &&
                 creationInfo->ImageFileName->Length > 0)
        {
            imageName = creationInfo->ImageFileName;
        }

        const UINT32 newPid = HandleToULong(processId);
        const UINT32 parentPid = HandleToULong(creationInfo->ParentProcessId);
        const bool sameCreator = creationInfo->ParentProcessId == creationInfo->CreatingThreadId.UniqueProcess;

        APP_ROUTE_CONFIG_REQUEST matchedConfig = {};
        UINT32 matchedPriority = 0;
        bool matchedExplicit = false;
        bool matchedRelayAlive = false;

        if (imageName != nullptr)
        {
            KeEnterCriticalRegion();
            ExAcquireResourceSharedLite(&RulesLock, TRUE);
            if (ActiveRules != nullptr)
            {
                for (UINT32 i = 0; i < ActiveRules->Count; ++i)
                {
                    RuleEntry& rule = ActiveRules->Entries[i];
                    if (rule.RelayPid == newPid) continue;
                    if (RtlEqualUnicodeString(&rule.NtPath, imageName, TRUE) != FALSE)
                    {
                        matchedConfig.Magic = APP_ROUTE_MAGIC;
                        matchedConfig.Version = APP_ROUTE_ABI_VERSION;
                        matchedConfig.Size = sizeof(matchedConfig);
                        matchedConfig.RuleId = rule.RuleId;
                        matchedConfig.ProxyId = rule.ProxyId;
                        matchedConfig.TargetPid = newPid;
                        matchedConfig.RelayPid = rule.RelayPid;
                        matchedConfig.RelayCreationTime = rule.RelayCreationTime;
                        matchedConfig.RelayPort = rule.RelayPort;
                        matchedConfig.Mode = rule.Mode;
                        matchedConfig.Reserved = rule.Flags;
                        matchedPriority = rule.Priority;
                        matchedRelayAlive = InterlockedCompareExchange(&rule.RelayAlive, 0, 0) != 0;
                        matchedExplicit = true;
                        break;
                    }
                }
            }
            ExReleaseResourceLite(&RulesLock);
            KeLeaveCriticalRegion();
        }
        if (locatedImageName != nullptr) ExFreePool(locatedImageName);

        APP_ROUTE_CONFIG_REQUEST parentConfig = {};
        UINT32 parentPriority = 0;
        bool parentRelayAlive = false;
        bool foundParent = false;

        KIRQL oldIrql;
        if (sameCreator)
        {
            KeAcquireSpinLock(&ConfigLock, &oldIrql);
            for (UINT32 i = 0; i < ConfigCount; ++i)
            {
                if (ConfigSlots[i].TargetAlive && ConfigSlots[i].Config.TargetPid == parentPid &&
                    (ConfigSlots[i].Config.Reserved & APP_ROUTE_CONFIG_INCLUDE_CHILDREN) != 0)
                {
                    parentConfig = ConfigSlots[i].Config;
                    parentPriority = ConfigSlots[i].RulePriority;
                    parentRelayAlive = ConfigSlots[i].RelayAlive;
                    foundParent = true;
                    break;
                }
            }
            KeReleaseSpinLock(&ConfigLock, oldIrql);
        }

        const bool useExplicit = matchedExplicit && (!foundParent || matchedPriority <= parentPriority);
        if (!useExplicit && !foundParent) return;
        if (!useExplicit && !NT_SUCCESS(ValidateProcess(parentPid, parentConfig.TargetCreationTime)))
            return;

        if (useExplicit && matchedConfig.Mode == AppRouteProxy && matchedRelayAlive)
        {
            matchedRelayAlive = NT_SUCCESS(ValidateProcess(matchedConfig.RelayPid, matchedConfig.RelayCreationTime));
        }

        const INT64 childCreationTime = static_cast<INT64>(PsGetProcessCreateTimeQuadPart(process));
        if (childCreationTime <= 0)
        {
            creationInfo->CreationStatus = STATUS_UNSUCCESSFUL;
            return;
        }

        for (;;)
        {
            KeAcquireSpinLock(&ConfigLock, &oldIrql);
            if (CurrentGeneration == 0)
            {
                KeReleaseSpinLock(&ConfigLock, oldIrql);
                return;
            }
            if (!useExplicit)
            {
                bool parentStillRegistered = false;
                for (UINT32 i = 0; i < ConfigCount; ++i)
                {
                    if (ConfigSlots[i].TargetAlive && ConfigSlots[i].Config.TargetPid == parentPid &&
                        ConfigSlots[i].Config.TargetCreationTime == parentConfig.TargetCreationTime &&
                        (ConfigSlots[i].Config.Reserved & APP_ROUTE_CONFIG_INCLUDE_CHILDREN) != 0)
                    {
                        parentConfig = ConfigSlots[i].Config;
                        parentPriority = ConfigSlots[i].RulePriority;
                        parentRelayAlive = ConfigSlots[i].RelayAlive;
                        parentStillRegistered = true;
                        break;
                    }
                }
                if (!parentStillRegistered)
                {
                    KeReleaseSpinLock(&ConfigLock, oldIrql);
                    creationInfo->CreationStatus = STATUS_ACCESS_DENIED;
                    return;
                }
            }

            UINT32 slot = ConfigCount;
            for (UINT32 i = 0; i < ConfigCount; ++i)
            {
                if (!ConfigSlots[i].TargetAlive) { slot = i; break; }
            }
            if (slot == ConfigCapacity)
            {
                if (ConfigCapacity >= APP_ROUTE_HARD_MAX_SLOTS)
                {
                    KeReleaseSpinLock(&ConfigLock, oldIrql);
                    creationInfo->CreationStatus = STATUS_INSUFFICIENT_RESOURCES;
                    return;
                }
                UINT32 nextCap = ConfigCapacity == 0 ? APP_ROUTE_INITIAL_CAPACITY : ConfigCapacity * 2;
                if (nextCap > APP_ROUTE_HARD_MAX_SLOTS) nextCap = APP_ROUTE_HARD_MAX_SLOTS;
                KeReleaseSpinLock(&ConfigLock, oldIrql);

                ConfigSlot* grown = AllocateSlots(nextCap);
                if (grown == nullptr)
                {
                    creationInfo->CreationStatus = STATUS_INSUFFICIENT_RESOURCES;
                    return;
                }
                ConfigSlot* toFree = grown;
                KeAcquireSpinLock(&ConfigLock, &oldIrql);
                if (nextCap > ConfigCapacity)
                {
                    if (ConfigCount > 0 && ConfigSlots != nullptr)
                        RtlCopyMemory(grown, ConfigSlots, static_cast<SIZE_T>(ConfigCount) * sizeof(ConfigSlot));
                    toFree = ConfigSlots;
                    ConfigSlots = grown;
                    ConfigCapacity = nextCap;
                }
                KeReleaseSpinLock(&ConfigLock, oldIrql);
                if (toFree != nullptr) ExFreePoolWithTag(toFree, PoolTag);
                continue;
            }

            if (slot == ConfigCount) ++ConfigCount;
            if (useExplicit)
            {
                matchedConfig.TargetPid = newPid;
                matchedConfig.TargetCreationTime = childCreationTime;
                matchedConfig.Generation = CurrentGeneration;
                ConfigSlots[slot].Config = matchedConfig;
                ConfigSlots[slot].RulePriority = matchedPriority;
                ConfigSlots[slot].TargetAlive = true;
                ConfigSlots[slot].RelayAlive = matchedRelayAlive;
                ConfigSlots[slot].Inherited = false;
                ConfigSlots[slot].KernelMatched = true;
            }
            else
            {
                parentConfig.TargetPid = newPid;
                parentConfig.TargetCreationTime = childCreationTime;
                parentConfig.Generation = CurrentGeneration;
                ConfigSlots[slot].Config = parentConfig;
                ConfigSlots[slot].RulePriority = parentPriority;
                ConfigSlots[slot].TargetAlive = true;
                ConfigSlots[slot].RelayAlive = parentRelayAlive;
                ConfigSlots[slot].Inherited = true;
                ConfigSlots[slot].KernelMatched = false;
            }
            KeReleaseSpinLock(&ConfigLock, oldIrql);
            if (useExplicit)
            {
                InterlockedIncrement64(&KernelMatchesCount);
            }
            return;
        }
    }

    bool relayExited = false;
    KIRQL oldIrql;
    KeAcquireSpinLock(&ConfigLock, &oldIrql);
    const UINT32 pid = HandleToULong(processId);
    for (UINT32 i = 0; i < ConfigCount; ++i)
    {
        if (pid == ConfigSlots[i].Config.TargetPid) ConfigSlots[i].TargetAlive = false;
        if (pid == ConfigSlots[i].Config.RelayPid)
        {
            ConfigSlots[i].RelayAlive = false;
            relayExited = true;
        }
    }
    KeReleaseSpinLock(&ConfigLock, oldIrql);

    if (RulesLockInitialized)
    {
        KeEnterCriticalRegion();
        ExAcquireResourceSharedLite(&RulesLock, TRUE);
        if (ActiveRules != nullptr)
        {
            for (UINT32 i = 0; i < ActiveRules->Count; ++i)
            {
                if (pid == ActiveRules->Entries[i].RelayPid)
                {
                    InterlockedExchange(&ActiveRules->Entries[i].RelayAlive, 0);
                    relayExited = true;
                }
            }
        }
        ExReleaseResourceLite(&RulesLock);
        KeLeaveCriticalRegion();
    }

    if (relayExited && InterlockedCompareExchange(&Unloading, 0, 0) == 0)
    {
        AbortIncompatibleFlows();
    }
}

bool FindConfiguration(UINT64 processId, APP_ROUTE_CONFIG_REQUEST* config, bool* relayAlive)
{
    bool found = false;
    KIRQL oldIrql;
    KeAcquireSpinLock(&ConfigLock, &oldIrql);
    for (UINT32 i = 0; i < ConfigCount; ++i)
    {
        if (ConfigSlots[i].TargetAlive && processId == ConfigSlots[i].Config.TargetPid)
        {
            *config = ConfigSlots[i].Config;
            bool alive = ConfigSlots[i].RelayAlive;
            if (alive && RelayWatchdog.Active &&
                ConfigSlots[i].Config.RelayPid == RelayWatchdog.RelayPid &&
                (RelayWatchdog.TimedOut ||
                 (NowMs() - RelayWatchdog.LastHeartbeatTickMs) > RelayWatchdog.TimeoutMs))
            {
                alive = false;
            }
            *relayAlive = alive;
            found = true;
            break;
        }
    }
    KeReleaseSpinLock(&ConfigLock, oldIrql);
    return found;
}

void RevokeRelayForPid(UINT32 relayPid, bool isTimeout)
{
    if (relayPid == 0) return;

    KIRQL oldIrql;
    KeAcquireSpinLock(&ConfigLock, &oldIrql);
    for (UINT32 i = 0; i < ConfigCount; ++i)
    {
        if (ConfigSlots[i].Config.RelayPid == relayPid)
            ConfigSlots[i].RelayAlive = false;
    }
    KeReleaseSpinLock(&ConfigLock, oldIrql);

    if (RulesLockInitialized)
    {
        KeEnterCriticalRegion();
        ExAcquireResourceSharedLite(&RulesLock, TRUE);
        if (ActiveRules != nullptr)
        {
            for (UINT32 i = 0; i < ActiveRules->Count; ++i)
            {
                if (ActiveRules->Entries[i].RelayPid == relayPid)
                    InterlockedExchange(&ActiveRules->Entries[i].RelayAlive, 0);
            }
        }
        ExReleaseResourceLite(&RulesLock);
        KeLeaveCriticalRegion();
    }

    if (isTimeout)
        InterlockedIncrement64(&WatchdogTimeoutsCount);
    else
        InterlockedIncrement64(&RelayRevocationsCount);

    if (InterlockedCompareExchange(&Unloading, 0, 0) == 0)
        AbortIncompatibleFlows();
}

void WatchdogThreadProc(PVOID)
{
    LARGE_INTEGER interval;
    interval.QuadPart = -2500000LL; // 250ms relative
    while (InterlockedCompareExchange(&Unloading, 0, 0) == 0)
    {
        const NTSTATUS waitStatus = KeWaitForSingleObject(
            &WatchdogStopEvent, Executive, KernelMode, FALSE, &interval);
        if (waitStatus == STATUS_SUCCESS || InterlockedCompareExchange(&Unloading, 0, 0) != 0)
            break;

        UINT32 timedOutPid = 0;
        KIRQL oldIrql;
        KeAcquireSpinLock(&ConfigLock, &oldIrql);
        if (RelayWatchdog.Active && !RelayWatchdog.TimedOut &&
            (NowMs() - RelayWatchdog.LastHeartbeatTickMs) > RelayWatchdog.TimeoutMs)
        {
            RelayWatchdog.TimedOut = true;
            timedOutPid = RelayWatchdog.RelayPid;
        }
        KeReleaseSpinLock(&ConfigLock, oldIrql);

        if (timedOutPid != 0)
            RevokeRelayForPid(timedOutPid, true);
    }
    PsTerminateSystemThread(STATUS_SUCCESS);
}

NTSTATUS ValidateConfiguration(const APP_ROUTE_CONFIG_REQUEST& proposed)
{
    if (proposed.Magic != APP_ROUTE_MAGIC || proposed.Version != APP_ROUTE_ABI_VERSION ||
        proposed.Size != sizeof(proposed) || proposed.Generation == 0 ||
        IsZeroGuid(proposed.RuleId) || proposed.TargetPid == 0 ||
        proposed.TargetCreationTime <= 0 ||
        (proposed.Reserved & ~APP_ROUTE_CONFIG_INCLUDE_CHILDREN) != 0)
        return STATUS_INVALID_PARAMETER;
    if (proposed.Mode == AppRouteProxy)
    {
        if (IsZeroGuid(proposed.ProxyId) || proposed.RelayPid == 0 ||
            proposed.RelayPid == proposed.TargetPid || proposed.RelayCreationTime <= 0 ||
            proposed.RelayPort == 0)
            return STATUS_INVALID_PARAMETER;
    }
    else if (proposed.Mode == AppRouteBlock)
    {
        if (!IsZeroGuid(proposed.ProxyId) || proposed.RelayPid != 0 ||
            proposed.RelayCreationTime != 0 || proposed.RelayPort != 0)
            return STATUS_INVALID_PARAMETER;
    }
    else return STATUS_INVALID_PARAMETER;

    return STATUS_SUCCESS;
}

NTSTATUS PublishConfigurations(const APP_ROUTE_CONFIG_REQUEST* proposed,
    UINT16 count, UINT64 generation)
{
    if (count == 0 || count > APP_ROUTE_MAX_ROUTES || generation == 0)
        return STATUS_INVALID_PARAMETER;
    for (UINT16 i = 0; i < count; ++i)
    {
        NTSTATUS status = ValidateConfiguration(proposed[i]);
        if (!NT_SUCCESS(status)) return status;
        if (proposed[i].Generation != generation) return STATUS_INVALID_PARAMETER;
        for (UINT16 j = 0; j < i; ++j)
        {
            if (proposed[i].TargetPid == proposed[j].TargetPid ||
                proposed[i].TargetPid == proposed[j].RelayPid ||
                (proposed[i].RelayPid != 0 && proposed[i].RelayPid == proposed[j].TargetPid))
                return STATUS_INVALID_PARAMETER;
        }
        status = ValidateProcess(proposed[i].TargetPid, proposed[i].TargetCreationTime);
        if (!NT_SUCCESS(status)) return status;
        if (proposed[i].Mode == AppRouteProxy)
        {
            status = ValidateProcess(proposed[i].RelayPid, proposed[i].RelayCreationTime);
            if (!NT_SUCCESS(status)) return status;
        }
    }

    UINT32 targetCapacity = APP_ROUTE_INITIAL_CAPACITY;
    while (targetCapacity < count && targetCapacity < APP_ROUTE_HARD_MAX_SLOTS)
        targetCapacity *= 2;
    if (targetCapacity > APP_ROUTE_HARD_MAX_SLOTS) targetCapacity = APP_ROUTE_HARD_MAX_SLOTS;

    KIRQL oldIrql;
    for (;;)
    {
        ConfigSlot* nextSlots = AllocateSlots(targetCapacity);
        if (nextSlots == nullptr) return STATUS_INSUFFICIENT_RESOURCES;
        for (UINT16 i = 0; i < count; ++i)
        {
            nextSlots[i].Config = proposed[i];
            nextSlots[i].TargetAlive = true;
            nextSlots[i].RelayAlive = proposed[i].Mode == AppRouteProxy;
        }
        UINT32 nextCount = count;

        KeEnterCriticalRegion();
        ExAcquireResourceSharedLite(&RulesLock, TRUE);
        KeAcquireSpinLock(&ConfigLock, &oldIrql);

        if (generation <= CurrentGeneration)
        {
            KeReleaseSpinLock(&ConfigLock, oldIrql);
            ExReleaseResourceLite(&RulesLock);
            KeLeaveCriticalRegion();
            ExFreePoolWithTag(nextSlots, PoolTag);
            return STATUS_REVISION_MISMATCH;
        }

        for (UINT16 i = 0; i < count; ++i)
        {
            nextSlots[i].RulePriority = LookupRulePriorityLocked(proposed[i].RuleId);
        }

        UINT32 needed = count;
        for (UINT32 i = 0; i < ConfigCount; ++i)
        {
            const ConfigSlot& old = ConfigSlots[i];
            if (!(old.Inherited || old.KernelMatched) || !old.TargetAlive) continue;
            bool alreadyPresent = false;
            for (UINT16 j = 0; j < count; ++j)
            {
                if (proposed[j].TargetPid == old.Config.TargetPid)
                {
                    alreadyPresent = true;
                    break;
                }
            }
            if (!alreadyPresent) ++needed;
        }
        if (needed > APP_ROUTE_HARD_MAX_SLOTS)
        {
            KeReleaseSpinLock(&ConfigLock, oldIrql);
            ExReleaseResourceLite(&RulesLock);
            KeLeaveCriticalRegion();
            ExFreePoolWithTag(nextSlots, PoolTag);
            return STATUS_INSUFFICIENT_RESOURCES;
        }
        if (needed > targetCapacity)
        {
            UINT32 grown = targetCapacity;
            while (grown < needed && grown < APP_ROUTE_HARD_MAX_SLOTS) grown *= 2;
            if (grown > APP_ROUTE_HARD_MAX_SLOTS) grown = APP_ROUTE_HARD_MAX_SLOTS;
            KeReleaseSpinLock(&ConfigLock, oldIrql);
            ExReleaseResourceLite(&RulesLock);
            KeLeaveCriticalRegion();
            ExFreePoolWithTag(nextSlots, PoolTag);
            targetCapacity = grown;
            continue;
        }
        for (UINT32 i = 0; i < ConfigCount; ++i)
        {
            const ConfigSlot old = ConfigSlots[i];
            if (!(old.Inherited || old.KernelMatched) || !old.TargetAlive) continue;
            bool alreadyPresent = false;
            for (UINT16 j = 0; j < count; ++j)
            {
                if (proposed[j].TargetPid == old.Config.TargetPid)
                {
                    alreadyPresent = true;
                    break;
                }
            }
            if (alreadyPresent) continue;
            nextSlots[nextCount] = old;
            nextSlots[nextCount].Config.Generation = generation;
            for (UINT16 j = 0; j < count; ++j)
            {
                if (RtlEqualMemory(&proposed[j].RuleId, &old.Config.RuleId, sizeof(GUID)) &&
                    (proposed[j].Mode != old.Config.Mode ||
                     !RtlEqualMemory(&proposed[j].ProxyId, &old.Config.ProxyId, sizeof(GUID)) ||
                     proposed[j].RelayPid != old.Config.RelayPid ||
                     proposed[j].RelayCreationTime != old.Config.RelayCreationTime))
                {
                    nextSlots[nextCount].Config.Mode = AppRouteBlock;
                    RtlZeroMemory(&nextSlots[nextCount].Config.ProxyId, sizeof(GUID));
                    nextSlots[nextCount].Config.RelayPid = 0;
                    nextSlots[nextCount].Config.RelayCreationTime = 0;
                    nextSlots[nextCount].Config.RelayPort = 0;
                    nextSlots[nextCount].RelayAlive = false;
                    break;
                }
            }
            ++nextCount;
        }
        ConfigSlot* oldSlots = ConfigSlots;
        ConfigSlots = nextSlots;
        ConfigCapacity = targetCapacity;
        ConfigCount = nextCount;
        CurrentGeneration = generation;
        KeReleaseSpinLock(&ConfigLock, oldIrql);
        ExReleaseResourceLite(&RulesLock);
        KeLeaveCriticalRegion();
        if (oldSlots != nullptr) ExFreePoolWithTag(oldSlots, PoolTag);
        break;
    }

    // Close the exit window between process validation and the snapshot swap.
    for (UINT16 i = 0; i < count; ++i)
    {
        const bool targetStillAlive = NT_SUCCESS(ValidateProcess(proposed[i].TargetPid,
            proposed[i].TargetCreationTime));
        const bool relayStillAlive = proposed[i].Mode != AppRouteProxy ||
            NT_SUCCESS(ValidateProcess(proposed[i].RelayPid, proposed[i].RelayCreationTime));
        if (!targetStillAlive || !relayStillAlive)
        {
            KeAcquireSpinLock(&ConfigLock, &oldIrql);
            if (CurrentGeneration == generation && i < ConfigCount &&
                ConfigSlots[i].Config.TargetPid == proposed[i].TargetPid &&
                ConfigSlots[i].Config.TargetCreationTime == proposed[i].TargetCreationTime)
            {
                if (!targetStillAlive) ConfigSlots[i].TargetAlive = false;
                if (!relayStillAlive) ConfigSlots[i].RelayAlive = false;
            }
            KeReleaseSpinLock(&ConfigLock, oldIrql);
        }
    }

    AbortIncompatibleFlows();
    return STATUS_SUCCESS;
}

NTSTATUS SetConfiguration(const APP_ROUTE_CONFIG_REQUEST& proposed)
{
    return PublishConfigurations(&proposed, 1, proposed.Generation);
}

NTSTATUS SetSnapshot(const void* input, ULONG length)
{
    if (length < sizeof(APP_ROUTE_SNAPSHOT_HEADER)) return STATUS_INVALID_BUFFER_SIZE;
    const auto header = static_cast<const APP_ROUTE_SNAPSHOT_HEADER*>(input);
    if (header->Magic != APP_ROUTE_MAGIC || header->Version != APP_ROUTE_SNAPSHOT_VERSION ||
        header->Size != sizeof(*header) || header->Count == 0 ||
        header->Count > APP_ROUTE_MAX_ROUTES || header->Reserved0 != 0 ||
        header->Reserved1 != 0 ||
        length != sizeof(*header) + header->Count * sizeof(APP_ROUTE_CONFIG_ENTRY))
        return STATUS_INVALID_PARAMETER;

    const SIZE_T proposedBytes = static_cast<SIZE_T>(header->Count) * sizeof(APP_ROUTE_CONFIG_REQUEST);
    auto proposed = static_cast<APP_ROUTE_CONFIG_REQUEST*>(
        ExAllocatePool2(POOL_FLAG_NON_PAGED, proposedBytes, PoolTag));
    if (proposed == nullptr) return STATUS_INSUFFICIENT_RESOURCES;
    const auto entries = reinterpret_cast<const APP_ROUTE_CONFIG_ENTRY*>(header + 1);
    for (UINT16 i = 0; i < header->Count; ++i)
    {
        proposed[i].Magic = APP_ROUTE_MAGIC;
        proposed[i].Version = APP_ROUTE_ABI_VERSION;
        proposed[i].Size = sizeof(APP_ROUTE_CONFIG_REQUEST);
        proposed[i].Generation = header->Generation;
        proposed[i].RuleId = entries[i].RuleId;
        proposed[i].ProxyId = entries[i].ProxyId;
        proposed[i].TargetPid = entries[i].TargetPid;
        proposed[i].RelayPid = entries[i].RelayPid;
        proposed[i].TargetCreationTime = entries[i].TargetCreationTime;
        proposed[i].RelayCreationTime = entries[i].RelayCreationTime;
        proposed[i].RelayPort = entries[i].RelayPort;
        proposed[i].Mode = entries[i].Mode;
        proposed[i].Reserved = entries[i].Reserved;
    }
    const NTSTATUS status = PublishConfigurations(proposed, header->Count, header->Generation);
    ExFreePoolWithTag(proposed, PoolTag);
    return status;
}

NTSTATUS SetRules(const void* input, ULONG length)
{
    if (length < sizeof(APP_ROUTE_RULES_HEADER)) return STATUS_INVALID_BUFFER_SIZE;
    const auto header = static_cast<const APP_ROUTE_RULES_HEADER*>(input);
    if (header->Magic != APP_ROUTE_MAGIC || header->Version != APP_ROUTE_RULES_VERSION ||
        header->Size != sizeof(*header) || header->Generation == 0 ||
        header->Count > APP_ROUTE_MAX_ROUTES || header->Reserved0 != 0 ||
        header->Reserved1 != 0)
        return STATUS_INVALID_PARAMETER;

    const auto* cursor = static_cast<const UINT8*>(input) + sizeof(APP_ROUTE_RULES_HEADER);
    SIZE_T offset = sizeof(APP_ROUTE_RULES_HEADER);
    SIZE_T totalChars = 0;
    UINT32 prevPriority = 0;

    for (UINT16 i = 0; i < header->Count; ++i)
    {
        if (length - offset < sizeof(APP_ROUTE_RULE_ENTRY)) return STATUS_INVALID_BUFFER_SIZE;
        APP_ROUTE_RULE_ENTRY entry = {};
        RtlCopyMemory(&entry, cursor, sizeof(entry));
        cursor += sizeof(entry);
        offset += sizeof(entry);

        if (IsZeroGuid(entry.RuleId) || entry.Reserved != 0 ||
            (entry.Flags & ~APP_ROUTE_CONFIG_INCLUDE_CHILDREN) != 0 ||
            entry.PathCharLength == 0 || entry.PathCharLength > APP_ROUTE_MAX_RULE_PATH_CHARS)
            return STATUS_INVALID_PARAMETER;
        if (i > 0 && entry.Priority <= prevPriority) return STATUS_INVALID_PARAMETER;
        prevPriority = entry.Priority;

        if (entry.Mode == AppRouteProxy)
        {
            if (IsZeroGuid(entry.ProxyId) || entry.RelayPid == 0 ||
                entry.RelayCreationTime <= 0 || entry.RelayPort == 0)
                return STATUS_INVALID_PARAMETER;
        }
        else if (entry.Mode == AppRouteBlock)
        {
            if (!IsZeroGuid(entry.ProxyId) || entry.RelayPid != 0 ||
                entry.RelayCreationTime != 0 || entry.RelayPort != 0)
                return STATUS_INVALID_PARAMETER;
        }
        else return STATUS_INVALID_PARAMETER;

        const SIZE_T pathBytes = static_cast<SIZE_T>(entry.PathCharLength) * sizeof(WCHAR);
        if (length - offset < pathBytes) return STATUS_INVALID_BUFFER_SIZE;

        const auto* chars = reinterpret_cast<const WCHAR*>(cursor);
        if (chars[0] != L'\\') return STATUS_INVALID_PARAMETER;
        for (UINT32 c = 0; c < entry.PathCharLength; ++c)
        {
            if (chars[c] == L'\0') return STATUS_INVALID_PARAMETER;
        }
        if (entry.Mode == AppRouteProxy)
        {
            const NTSTATUS procStatus = ValidateProcess(entry.RelayPid, entry.RelayCreationTime);
            if (!NT_SUCCESS(procStatus)) return procStatus;
        }

        totalChars += entry.PathCharLength;
        cursor += pathBytes;
        offset += pathBytes;
    }

    if (offset != length) return STATUS_INVALID_PARAMETER;

    RuleTableBlock* newTable = nullptr;
    if (header->Count > 0)
    {
        newTable = static_cast<RuleTableBlock*>(
            ExAllocatePool2(POOL_FLAG_NON_PAGED, sizeof(RuleTableBlock), PoolTag));
        if (newTable == nullptr) return STATUS_INSUFFICIENT_RESOURCES;
        RtlZeroMemory(newTable, sizeof(*newTable));

        newTable->Entries = static_cast<RuleEntry*>(ExAllocatePool2(
            POOL_FLAG_NON_PAGED, static_cast<SIZE_T>(header->Count) * sizeof(RuleEntry), PoolTag));
        newTable->Strings = static_cast<WCHAR*>(ExAllocatePool2(
            POOL_FLAG_NON_PAGED, totalChars * sizeof(WCHAR), PoolTag));
        if (newTable->Entries == nullptr || newTable->Strings == nullptr)
        {
            FreeRuleTable(newTable);
            return STATUS_INSUFFICIENT_RESOURCES;
        }

        newTable->Count = header->Count;
        newTable->Generation = header->Generation;

        cursor = static_cast<const UINT8*>(input) + sizeof(APP_ROUTE_RULES_HEADER);
        WCHAR* stringCursor = newTable->Strings;
        for (UINT16 i = 0; i < header->Count; ++i)
        {
            APP_ROUTE_RULE_ENTRY src = {};
            RtlCopyMemory(&src, cursor, sizeof(src));
            cursor += sizeof(src);
            const SIZE_T pathBytes = static_cast<SIZE_T>(src.PathCharLength) * sizeof(WCHAR);

            RuleEntry& dst = newTable->Entries[i];
            dst.RuleId = src.RuleId;
            dst.ProxyId = src.ProxyId;
            dst.Priority = src.Priority;
            dst.RelayPid = src.RelayPid;
            dst.RelayCreationTime = src.RelayCreationTime;
            dst.RelayPort = src.RelayPort;
            dst.Mode = src.Mode;
            dst.Flags = src.Flags;
            dst.RelayAlive = src.Mode == AppRouteProxy ? 1 : 0;
            dst.NtPath.Buffer = stringCursor;
            dst.NtPath.Length = static_cast<USHORT>(pathBytes);
            dst.NtPath.MaximumLength = static_cast<USHORT>(pathBytes);
            RtlCopyMemory(stringCursor, cursor, pathBytes);

            stringCursor += src.PathCharLength;
            cursor += pathBytes;
        }
    }

    RuleTableBlock* oldTable = nullptr;
    KIRQL oldIrql;
    KeEnterCriticalRegion();
    ExAcquireResourceExclusiveLite(&RulesLock, TRUE);
    KeAcquireSpinLock(&ConfigLock, &oldIrql);

    if (header->Generation <= CurrentGeneration)
    {
        KeReleaseSpinLock(&ConfigLock, oldIrql);
        ExReleaseResourceLite(&RulesLock);
        KeLeaveCriticalRegion();
        FreeRuleTable(newTable);
        return STATUS_REVISION_MISMATCH;
    }

    oldTable = ActiveRules;
    ActiveRules = newTable;
    CurrentGeneration = header->Generation;

    for (UINT32 i = 0; i < ConfigCount; ++i)
    {
        if (!ConfigSlots[i].TargetAlive) continue;
        ConfigSlots[i].Config.Generation = header->Generation;
        if (newTable == nullptr) continue;

        for (UINT32 j = 0; j < newTable->Count; ++j)
        {
            const RuleEntry& rule = newTable->Entries[j];
            if (RtlEqualMemory(&ConfigSlots[i].Config.RuleId, &rule.RuleId, sizeof(GUID)) == FALSE)
                continue;

            ConfigSlots[i].RulePriority = rule.Priority;
            if (rule.Mode == AppRouteBlock)
            {
                ConfigSlots[i].Config.Mode = AppRouteBlock;
                RtlZeroMemory(&ConfigSlots[i].Config.ProxyId, sizeof(GUID));
                ConfigSlots[i].Config.RelayPid = 0;
                ConfigSlots[i].Config.RelayCreationTime = 0;
                ConfigSlots[i].Config.RelayPort = 0;
                ConfigSlots[i].RelayAlive = false;
            }
            else if (ConfigSlots[i].Config.Mode != rule.Mode ||
                RtlEqualMemory(&ConfigSlots[i].Config.ProxyId, &rule.ProxyId, sizeof(GUID)) == FALSE ||
                ConfigSlots[i].Config.RelayPid != rule.RelayPid ||
                ConfigSlots[i].Config.RelayCreationTime != rule.RelayCreationTime ||
                ConfigSlots[i].Config.RelayPort != rule.RelayPort)
            {
                if (ConfigSlots[i].Inherited)
                {
                    ConfigSlots[i].Config.Mode = AppRouteBlock;
                    RtlZeroMemory(&ConfigSlots[i].Config.ProxyId, sizeof(GUID));
                    ConfigSlots[i].Config.RelayPid = 0;
                    ConfigSlots[i].Config.RelayCreationTime = 0;
                    ConfigSlots[i].Config.RelayPort = 0;
                    ConfigSlots[i].RelayAlive = false;
                }
                else
                {
                    ConfigSlots[i].Config.Mode = rule.Mode;
                    ConfigSlots[i].Config.ProxyId = rule.ProxyId;
                    ConfigSlots[i].Config.RelayPid = rule.RelayPid;
                    ConfigSlots[i].Config.RelayCreationTime = rule.RelayCreationTime;
                    ConfigSlots[i].Config.RelayPort = rule.RelayPort;
                    ConfigSlots[i].Config.Reserved = rule.Flags;
                    ConfigSlots[i].RelayAlive = true;
                }
            }
            break;
        }
    }

    KeReleaseSpinLock(&ConfigLock, oldIrql);
    ExReleaseResourceLite(&RulesLock);
    KeLeaveCriticalRegion();
    FreeRuleTable(oldTable);

    // Close the exit window between relay validation and the rule swap.
    if (newTable != nullptr)
    {
        KeEnterCriticalRegion();
        ExAcquireResourceSharedLite(&RulesLock, TRUE);
        if (ActiveRules == newTable)
        {
            for (UINT32 i = 0; i < newTable->Count; ++i)
            {
                RuleEntry& rule = newTable->Entries[i];
                if (rule.Mode == AppRouteProxy &&
                    !NT_SUCCESS(ValidateProcess(rule.RelayPid, rule.RelayCreationTime)))
                {
                    InterlockedExchange(&rule.RelayAlive, 0);
                }
            }
        }
        ExReleaseResourceLite(&RulesLock);
        KeLeaveCriticalRegion();
    }

    AbortIncompatibleFlows();
    return STATUS_SUCCESS;
}

void ClearAll()
{
    RuleTableBlock* oldTable = nullptr;
    KIRQL oldIrql;
    KeEnterCriticalRegion();
    ExAcquireResourceExclusiveLite(&RulesLock, TRUE);
    KeAcquireSpinLock(&ConfigLock, &oldIrql);

    oldTable = ActiveRules;
    ActiveRules = nullptr;
    ConfigCount = 0;
    CurrentGeneration = 0;
    RtlZeroMemory(&RelayWatchdog, sizeof(RelayWatchdog));

    KeReleaseSpinLock(&ConfigLock, oldIrql);
    ExReleaseResourceLite(&RulesLock);
    KeLeaveCriticalRegion();

    FreeRuleTable(oldTable);
    AbortIncompatibleFlows();
}

NTSTATUS RegisterRelay(const APP_ROUTE_RELAY_REGISTER_REQUEST& req, PFILE_OBJECT fileObject)
{
    if (fileObject == nullptr ||
        req.Magic != APP_ROUTE_MAGIC || req.Version != APP_ROUTE_RELAY_VERSION ||
        req.Size != sizeof(req) || req.RelayPid == 0 || req.RelayPort == 0 ||
        req.RelayCreationTime <= 0 || req.Reserved0 != 0 || req.Reserved1 != 0 ||
        req.Generation == 0 ||
        req.TimeoutMs < APP_ROUTE_MIN_WATCHDOG_MS || req.TimeoutMs > APP_ROUTE_MAX_WATCHDOG_MS)
        return STATUS_INVALID_PARAMETER;

    const NTSTATUS procStatus = ValidateProcess(req.RelayPid, req.RelayCreationTime);
    if (!NT_SUCCESS(procStatus)) return procStatus;

    KIRQL oldIrql;
    KeAcquireSpinLock(&ConfigLock, &oldIrql);
    RelayWatchdog.Active = true;
    RelayWatchdog.TimedOut = false;
    RelayWatchdog.OwnerFileObject = fileObject;
    RelayWatchdog.RelayPid = req.RelayPid;
    RelayWatchdog.RelayCreationTime = req.RelayCreationTime;
    RelayWatchdog.RelayPort = req.RelayPort;
    RelayWatchdog.TimeoutMs = req.TimeoutMs;
    RelayWatchdog.LastHeartbeatTickMs = NowMs();
    KeReleaseSpinLock(&ConfigLock, oldIrql);
    return STATUS_SUCCESS;
}

NTSTATUS HandleHeartbeat(const APP_ROUTE_HEARTBEAT_REQUEST& req, PFILE_OBJECT fileObject)
{
    if (fileObject == nullptr ||
        req.Magic != APP_ROUTE_MAGIC || req.Version != APP_ROUTE_RELAY_VERSION ||
        req.Size != sizeof(req) || req.RelayPid == 0 ||
        req.RelayCreationTime <= 0 || req.Reserved != 0)
        return STATUS_INVALID_PARAMETER;

    NTSTATUS status = STATUS_SUCCESS;
    KIRQL oldIrql;
    KeAcquireSpinLock(&ConfigLock, &oldIrql);
    const UINT64 now = NowMs();
    if (!RelayWatchdog.Active || RelayWatchdog.TimedOut ||
        RelayWatchdog.OwnerFileObject != fileObject ||
        RelayWatchdog.RelayPid != req.RelayPid ||
        RelayWatchdog.RelayCreationTime != req.RelayCreationTime ||
        (now - RelayWatchdog.LastHeartbeatTickMs) > RelayWatchdog.TimeoutMs)
    {
        status = STATUS_DEVICE_NOT_READY;
    }
    else
    {
        RelayWatchdog.LastHeartbeatTickMs = now;
    }
    KeReleaseSpinLock(&ConfigLock, oldIrql);
    return status;
}

void QueryStatus(APP_ROUTE_STATUS_REPLY* reply)
{
    UINT32 rulesCount = 0;
    UINT32 liveRoutes = 0;
    UINT64 generation = 0;
    UINT32 relayHealthy = 0;

    KeEnterCriticalRegion();
    ExAcquireResourceSharedLite(&RulesLock, TRUE);
    if (ActiveRules != nullptr) rulesCount = ActiveRules->Count;
    ExReleaseResourceLite(&RulesLock);
    KeLeaveCriticalRegion();

    KIRQL oldIrql;
    KeAcquireSpinLock(&ConfigLock, &oldIrql);
    generation = CurrentGeneration;
    for (UINT32 i = 0; i < ConfigCount; ++i)
    {
        if (ConfigSlots[i].TargetAlive) ++liveRoutes;
    }
    if (RelayWatchdog.Active && !RelayWatchdog.TimedOut &&
        (NowMs() - RelayWatchdog.LastHeartbeatTickMs) <= RelayWatchdog.TimeoutMs)
    {
        relayHealthy = 1;
    }
    KeReleaseSpinLock(&ConfigLock, oldIrql);

    RtlZeroMemory(reply, sizeof(*reply));
    reply->Magic = APP_ROUTE_MAGIC;
    reply->Version = APP_ROUTE_STATUS_VERSION;
    reply->Size = sizeof(*reply);
    reply->Generation = generation;
    reply->LiveRoutes = liveRoutes;
    reply->Rules = rulesCount;
    reply->TrackedFlows = static_cast<UINT64>(InterlockedCompareExchange64(&TrackedFlowsCount, 0, 0));
    reply->AbortedFlows = static_cast<UINT64>(InterlockedCompareExchange64(&AbortedFlowsCount, 0, 0));
    reply->UntrackedFlows = static_cast<UINT64>(InterlockedCompareExchange64(&UntrackedFlowsCount, 0, 0));
    reply->KernelMatches = static_cast<UINT64>(InterlockedCompareExchange64(&KernelMatchesCount, 0, 0));
    reply->WatchdogTimeouts = static_cast<UINT64>(InterlockedCompareExchange64(&WatchdogTimeoutsCount, 0, 0));
    reply->RelayRevocations = static_cast<UINT64>(InterlockedCompareExchange64(&RelayRevocationsCount, 0, 0));
    reply->RelayHealthy = relayHealthy;
}

void NTAPI ClassifyConnect(
    const FWPS_INCOMING_VALUES0* values,
    const FWPS_INCOMING_METADATA_VALUES0* metadata,
    void*,
    const void* classifyContext,
    const FWPS_FILTER1* filter,
    UINT64,
    FWPS_CLASSIFY_OUT0* result)
{
    if ((result->rights & FWPS_RIGHT_ACTION_WRITE) == 0) return;
    result->actionType = FWP_ACTION_CONTINUE;
    if ((metadata->currentMetadataValues & FWPS_METADATA_FIELD_PROCESS_ID) == 0) return;

    APP_ROUTE_CONFIG_REQUEST config;
    bool relayAlive;
    if (!FindConfiguration(metadata->processId, &config, &relayAlive)) return;
    if (config.Mode == AppRouteBlock || !relayAlive) { Block(result); return; }
    const bool ipv6 = values->layerId == FWPS_LAYER_ALE_CONNECT_REDIRECT_V6;
    const UINT8 protocol = values->incomingValue[
        ipv6 ? FWPS_FIELD_ALE_CONNECT_REDIRECT_V6_IP_PROTOCOL :
               FWPS_FIELD_ALE_CONNECT_REDIRECT_V4_IP_PROTOCOL].value.uint8;
    if (protocol != TcpProtocol)
    {
        Block(result);
        return;
    }

    FWPS_CONNECTION_REDIRECT_STATE redirectState = FWPS_CONNECTION_NOT_REDIRECTED;
    if ((metadata->currentMetadataValues & FWPS_METADATA_FIELD_REDIRECT_RECORD_HANDLE) != 0)
        redirectState = FwpsQueryConnectionRedirectState0(metadata->redirectRecords,
            RedirectHandle, nullptr);
    if (redirectState == FWPS_CONNECTION_REDIRECTED_BY_SELF)
    {
        result->actionType = FWP_ACTION_PERMIT;
        return;
    }
    if (redirectState != FWPS_CONNECTION_NOT_REDIRECTED) { Block(result); return; }

    UINT64 classifyHandle = 0;
    NTSTATUS status = FwpsAcquireClassifyHandle0(const_cast<void*>(classifyContext), 0,
        &classifyHandle);
    if (!NT_SUCCESS(status)) { Block(result); return; }

    FWPS_CONNECT_REQUEST0* request = nullptr;
    status = FwpsAcquireWritableLayerDataPointer0(classifyHandle, filter->filterId, 0,
        reinterpret_cast<void**>(&request), result);
    if (!NT_SUCCESS(status))
    {
        FwpsReleaseClassifyHandle0(classifyHandle);
        Block(result);
        return;
    }

    APP_ROUTE_REDIRECT_CONTEXT* context = nullptr;
    bool canRedirect = request != nullptr;
    if (canRedirect)
    {
        context = static_cast<APP_ROUTE_REDIRECT_CONTEXT*>(
            ExAllocatePool2(POOL_FLAG_NON_PAGED, sizeof(APP_ROUTE_REDIRECT_CONTEXT), PoolTag));
        canRedirect = context != nullptr;
    }
    if (canRedirect)
    {
        RtlZeroMemory(context, sizeof(*context));
        context->Magic = APP_ROUTE_MAGIC;
        context->Version = APP_ROUTE_ABI_VERSION;
        context->Size = sizeof(*context);
        context->Generation = config.Generation;
        context->ConnectionId = static_cast<UINT64>(InterlockedIncrement64(&NextConnectionId));
        context->ProcessId = config.TargetPid;
        context->ProcessCreationTime = config.TargetCreationTime;
        context->RuleId = config.RuleId;
        context->ProxyId = config.ProxyId;
        if (ipv6)
        {
            const auto local = reinterpret_cast<const SOCKADDR_IN6*>(&request->localAddressAndPort);
            auto remote = reinterpret_cast<SOCKADDR_IN6*>(&request->remoteAddressAndPort);
            const UCHAR any[16] = {};
            canRedirect = local->sin6_family == AF_INET6 && remote->sin6_family == AF_INET6 &&
                RtlEqualMemory(&local->sin6_addr, any, sizeof(any));
            if (canRedirect)
            {
                context->AddressFamily = AF_INET6;
                context->DestinationPortNetwork = remote->sin6_port;
                RtlCopyMemory(context->DestinationAddress, &remote->sin6_addr, 16);
                context->ScopeId = remote->sin6_scope_id;
                RtlZeroMemory(&remote->sin6_addr, 16);
                reinterpret_cast<UCHAR*>(&remote->sin6_addr)[15] = 1;
                remote->sin6_scope_id = 0;
                remote->sin6_port = RtlUshortByteSwap(config.RelayPort);
            }
        }
        else
        {
            const auto local = reinterpret_cast<const SOCKADDR_IN*>(&request->localAddressAndPort);
            auto remote = reinterpret_cast<SOCKADDR_IN*>(&request->remoteAddressAndPort);
            const UCHAR any[4] = {};
            const UCHAR loopback[4] = { 127, 0, 0, 1 };
            canRedirect = local->sin_family == AF_INET && remote->sin_family == AF_INET &&
                RtlEqualMemory(&local->sin_addr, any, sizeof(any));
            if (canRedirect)
            {
                context->AddressFamily = AF_INET;
                context->DestinationPortNetwork = remote->sin_port;
                RtlCopyMemory(context->DestinationAddress, &remote->sin_addr, 4);
                RtlCopyMemory(&remote->sin_addr, loopback, 4);
                remote->sin_port = RtlUshortByteSwap(config.RelayPort);
            }
        }
        if (canRedirect)
        {
            request->localRedirectTargetPID = config.RelayPid;
            request->localRedirectHandle = RedirectHandle;
            request->localRedirectContext = context;
            request->localRedirectContextSize = sizeof(*context);
            context = nullptr; // Ownership passes to WFP when modified data is applied.
        }
    }
    if (context != nullptr) ExFreePoolWithTag(context, PoolTag);
    FwpsApplyModifiedLayerData0(classifyHandle, request, 0);
    FwpsReleaseClassifyHandle0(classifyHandle);
    if (canRedirect)
    {
        result->actionType = FWP_ACTION_PERMIT;
        result->rights |= FWPS_RIGHT_ACTION_WRITE;
    }
    else Block(result);
}

void NTAPI ClassifyAuthorization(
    const FWPS_INCOMING_VALUES0* values,
    const FWPS_INCOMING_METADATA_VALUES0* metadata,
    void*,
    const void*,
    const FWPS_FILTER1*,
    UINT64,
    FWPS_CLASSIFY_OUT0* result)
{
    if ((result->rights & FWPS_RIGHT_ACTION_WRITE) == 0) return;
    result->actionType = FWP_ACTION_CONTINUE;
    if ((metadata->currentMetadataValues & FWPS_METADATA_FIELD_PROCESS_ID) == 0) return;

    APP_ROUTE_CONFIG_REQUEST config;
    bool relayAlive;
    if (!FindConfiguration(metadata->processId, &config, &relayAlive)) return;
    if (config.Mode == AppRouteBlock || !relayAlive) { Block(result); return; }
    const bool ipv6 = values->layerId == FWPS_LAYER_ALE_AUTH_CONNECT_V6;
    const UINT32 flags = values->incomingValue[
        ipv6 ? FWPS_FIELD_ALE_AUTH_CONNECT_V6_FLAGS :
               FWPS_FIELD_ALE_AUTH_CONNECT_V4_FLAGS].value.uint32;
    const UINT32 requiredMetadata = FWPS_METADATA_FIELD_LOCAL_REDIRECT_TARGET_PID |
        FWPS_METADATA_FIELD_ORIGINAL_DESTINATION;
    if ((flags & FWP_CONDITION_FLAG_IS_CONNECTION_REDIRECTED) == 0 ||
        (metadata->currentMetadataValues & requiredMetadata) != requiredMetadata ||
        metadata->localRedirectTargetPID != config.RelayPid ||
        metadata->originalDestination == nullptr)
    {
        Block(result);
        return;
    }

    // Hard permit within our sublayer so lower-weight persistent Block guards do not block redirected traffic.
    result->actionType = FWP_ACTION_PERMIT;
    result->rights &= ~FWPS_RIGHT_ACTION_WRITE;
}

void NTAPI ClassifyFlowEstablished(
    const FWPS_INCOMING_VALUES0* values,
    const FWPS_INCOMING_METADATA_VALUES0* metadata,
    void*,
    const void*,
    const FWPS_FILTER1*,
    UINT64,
    FWPS_CLASSIFY_OUT0* result)
{
    // Inspection callout: WFP clears FWPS_RIGHT_ACTION_WRITE, so do not bail out on it.
    if ((result->rights & FWPS_RIGHT_ACTION_WRITE) != 0)
        result->actionType = FWP_ACTION_CONTINUE;
    if (InterlockedCompareExchange(&Unloading, 0, 0) != 0) return;

    const bool ipv6 = values->layerId == FWPS_LAYER_ALE_FLOW_ESTABLISHED_V6;
    const UINT8 protocol = values->incomingValue[
        ipv6 ? FWPS_FIELD_ALE_FLOW_ESTABLISHED_V6_IP_PROTOCOL :
               FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_IP_PROTOCOL].value.uint8;
    if (protocol != TcpProtocol) return;

    const UINT32 direction = values->incomingValue[
        ipv6 ? FWPS_FIELD_ALE_FLOW_ESTABLISHED_V6_DIRECTION :
               FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_DIRECTION].value.uint32;
    if (direction != FWP_DIRECTION_OUTBOUND) return;

    const UINT32 requiredMetadata = FWPS_METADATA_FIELD_FLOW_HANDLE | FWPS_METADATA_FIELD_PROCESS_ID;
    if ((metadata->currentMetadataValues & requiredMetadata) != requiredMetadata ||
        metadata->flowHandle == 0)
        return;

    const UINT32 calloutId = ipv6 ? FlowV6Id : FlowV4Id;
    if (calloutId == 0) return;

    APP_ROUTE_CONFIG_REQUEST config = {};
    bool relayAlive = false;
    const bool found = FindConfiguration(metadata->processId, &config, &relayAlive);

    auto* entry = static_cast<FLOW_ENTRY*>(
        ExAllocatePool2(POOL_FLAG_NON_PAGED, sizeof(FLOW_ENTRY), PoolTag));
    if (entry == nullptr)
    {
        InterlockedIncrement64(&UntrackedFlowsCount);
        return;
    }

    RtlZeroMemory(entry, sizeof(*entry));
    entry->FlowId = metadata->flowHandle;
    entry->LayerId = values->layerId;
    entry->CalloutId = calloutId;
    entry->Pid = static_cast<UINT32>(metadata->processId);
    entry->WasManaged = found;
    if (found)
    {
        entry->Generation = config.Generation;
        entry->RuleId = config.RuleId;
        entry->ProxyId = config.ProxyId;
        entry->RelayPid = config.RelayPid;
        entry->RelayCreationTime = config.RelayCreationTime;
        entry->RelayPort = config.RelayPort;
        entry->Mode = config.Mode;
    }

    KIRQL oldIrql;
    bool hitCap = false;
    bool stopping = false;
    KeAcquireSpinLock(&FlowLock, &oldIrql);
    if (InterlockedCompareExchange(&Unloading, 0, 0) != 0)
    {
        stopping = true;
    }
    else if (InterlockedCompareExchange64(&TrackedFlowsCount, 0, 0) >= MaxTrackedFlows)
    {
        hitCap = true;
    }
    else
    {
        InsertTailList(&ActiveFlows, &entry->Link);
        entry->InList = true;
        InterlockedIncrement64(&TrackedFlowsCount);
        if (InterlockedIncrement(&ActiveFlowContextCount) == 1)
        {
            KeClearEvent(&NoFlowContextsEvent);
        }
    }
    KeReleaseSpinLock(&FlowLock, oldIrql);

    if (stopping || hitCap)
    {
        ExFreePoolWithTag(entry, PoolTag);
        if (hitCap) InterlockedIncrement64(&UntrackedFlowsCount);
        return;
    }

    const NTSTATUS status = FwpsFlowAssociateContext0(
        entry->FlowId, entry->LayerId, entry->CalloutId, reinterpret_cast<UINT64>(entry));
    if (!NT_SUCCESS(status))
    {
        KeAcquireSpinLock(&FlowLock, &oldIrql);
        if (entry->InList)
        {
            RemoveEntryList(&entry->Link);
            entry->InList = false;
            InterlockedDecrement64(&TrackedFlowsCount);
        }
        if (InterlockedDecrement(&ActiveFlowContextCount) == 0)
        {
            KeSetEvent(&NoFlowContextsEvent, IO_NO_INCREMENT, FALSE);
        }
        KeReleaseSpinLock(&FlowLock, oldIrql);
        ExFreePoolWithTag(entry, PoolTag);
        InterlockedIncrement64(&UntrackedFlowsCount);
    }
}

void NTAPI FlowDeleteNotify(UINT16, UINT32, UINT64 flowContext)
{
    auto* entry = reinterpret_cast<FLOW_ENTRY*>(flowContext);
    if (entry == nullptr) return;

    KIRQL oldIrql;
    KeAcquireSpinLock(&FlowLock, &oldIrql);
    if (entry->InList)
    {
        RemoveEntryList(&entry->Link);
        entry->InList = false;
        InterlockedDecrement64(&TrackedFlowsCount);
    }
    if (InterlockedDecrement(&ActiveFlowContextCount) == 0)
    {
        KeSetEvent(&NoFlowContextsEvent, IO_NO_INCREMENT, FALSE);
    }
    KeReleaseSpinLock(&FlowLock, oldIrql);

    ExFreePoolWithTag(entry, PoolTag);
}

NTSTATUS NTAPI NotifyCallout(FWPS_CALLOUT_NOTIFY_TYPE, const GUID*, FWPS_FILTER1*)
{
    return STATUS_SUCCESS;
}

NTSTATUS LogWfpFailure(ULONG stage, NTSTATUS status)
{
    auto packet = static_cast<PIO_ERROR_LOG_PACKET>(
        IoAllocateErrorLogEntry(ControlDevice, sizeof(IO_ERROR_LOG_PACKET) + sizeof(ULONG)));
    if (packet != nullptr)
    {
        RtlZeroMemory(packet, sizeof(IO_ERROR_LOG_PACKET) + sizeof(ULONG));
        packet->ErrorCode = status;
        packet->FinalStatus = status;
        packet->UniqueErrorValue = stage;
        packet->DumpDataSize = 2 * sizeof(ULONG);
        packet->DumpData[0] = stage;
        packet->DumpData[1] = static_cast<ULONG>(status);
        IoWriteErrorLogEntry(packet);
    }
    return status;
}

NTSTATUS RegisterCallout(const GUID& key, const GUID& layer,
    WCHAR* calloutName, WCHAR* filterName, UINT32* calloutId,
    CalloutKind kind, ULONG stageBase)
{
    FWPS_CALLOUT1 kernelCallout = {};
    kernelCallout.calloutKey = key;
    if (kind == CalloutKind::FlowEstablished)
    {
        kernelCallout.classifyFn = ClassifyFlowEstablished;
        kernelCallout.flowDeleteFn = FlowDeleteNotify;
    }
    else
    {
        kernelCallout.classifyFn = kind == CalloutKind::Authorization
            ? ClassifyAuthorization : ClassifyConnect;
    }
    kernelCallout.notifyFn = NotifyCallout;
    NTSTATUS status = FwpsCalloutRegister1(ControlDevice, &kernelCallout, calloutId);
    if (!NT_SUCCESS(status)) return LogWfpFailure(stageBase + 1, status);

    FWPM_CALLOUT0 callout = {};
    callout.calloutKey = key;
    callout.displayData.name = calloutName;
    callout.providerKey = const_cast<GUID*>(&ProviderKey);
    callout.applicableLayer = layer;
    status = FwpmCalloutAdd0(Engine, &callout, nullptr, nullptr);
    if (!NT_SUCCESS(status)) return LogWfpFailure(stageBase + 2, status);

    FWPM_FILTER0 filter = {};
    filter.displayData.name = filterName;
    filter.providerKey = const_cast<GUID*>(&ProviderKey);
    filter.layerKey = layer;
    filter.subLayerKey = SublayerKey;
    filter.action.type = kind == CalloutKind::FlowEstablished
        ? FWP_ACTION_CALLOUT_INSPECTION : FWP_ACTION_CALLOUT_UNKNOWN;
    filter.action.calloutKey = key;
    filter.weight.type = FWP_UINT8;
    filter.weight.uint8 = 15;
    status = FwpmFilterAdd0(Engine, &filter, nullptr, nullptr);
    return NT_SUCCESS(status) ? status : LogWfpFailure(stageBase + 3, status);
}

NTSTATUS InstallWfp()
{
    HANDLE persistentEngine = nullptr;
    FWPM_SESSION0 persistentSession = {};
    NTSTATUS status = FwpmEngineOpen0(nullptr, RpcAuthnWinnt, nullptr, &persistentSession, &persistentEngine);
    if (!NT_SUCCESS(status)) return LogWfpFailure(1, status);

    FWPM_PROVIDER0 provider = {};
    provider.providerKey = ProviderKey;
    provider.displayData.name = ProviderName;
    provider.flags = FWPM_PROVIDER_FLAG_PERSISTENT;
    provider.serviceName = nullptr;
    status = FwpmProviderAdd0(persistentEngine, &provider, nullptr);
    if (status == STATUS_FWP_ALREADY_EXISTS) status = STATUS_SUCCESS;
    if (!NT_SUCCESS(status))
    {
        FwpmEngineClose0(persistentEngine);
        return LogWfpFailure(2, status);
    }

    FWPM_SUBLAYER0 sublayer = {};
    sublayer.subLayerKey = SublayerKey;
    sublayer.displayData.name = SublayerName;
    sublayer.flags = FWPM_SUBLAYER_FLAG_PERSISTENT;
    sublayer.providerKey = const_cast<GUID*>(&ProviderKey);
    sublayer.weight = 0x7fff;
    status = FwpmSubLayerAdd0(persistentEngine, &sublayer, nullptr);
    if (status == STATUS_FWP_ALREADY_EXISTS) status = STATUS_SUCCESS;
    FwpmEngineClose0(persistentEngine);
    if (!NT_SUCCESS(status)) return LogWfpFailure(3, status);

    FWPM_SESSION0 session = {};
    session.flags = FWPM_SESSION_FLAG_DYNAMIC;
    status = FwpmEngineOpen0(nullptr, RpcAuthnWinnt, nullptr, &session, &Engine);
    if (!NT_SUCCESS(status)) return LogWfpFailure(1, status);

    status = FwpsRedirectHandleCreate0(&ProviderKey, 0, &RedirectHandle);
    if (!NT_SUCCESS(status)) return LogWfpFailure(4, status);

    status = RegisterCallout(CalloutV4Key, FWPM_LAYER_ALE_CONNECT_REDIRECT_V4,
        CalloutV4Name, FilterV4Name, &CalloutV4Id, CalloutKind::Redirect, 10);
    if (!NT_SUCCESS(status)) return status;
    status = RegisterCallout(CalloutV6Key, FWPM_LAYER_ALE_CONNECT_REDIRECT_V6,
        CalloutV6Name, FilterV6Name, &CalloutV6Id, CalloutKind::Redirect, 20);
    if (!NT_SUCCESS(status)) return status;
    status = RegisterCallout(AuthV4Key, FWPM_LAYER_ALE_AUTH_CONNECT_V4,
        AuthV4Name, AuthFilterV4Name, &AuthV4Id, CalloutKind::Authorization, 30);
    if (!NT_SUCCESS(status)) return status;
    status = RegisterCallout(AuthV6Key, FWPM_LAYER_ALE_AUTH_CONNECT_V6,
        AuthV6Name, AuthFilterV6Name, &AuthV6Id, CalloutKind::Authorization, 40);
    if (!NT_SUCCESS(status)) return status;
    status = RegisterCallout(FlowV4Key, FWPM_LAYER_ALE_FLOW_ESTABLISHED_V4,
        FlowV4Name, FlowFilterV4Name, &FlowV4Id, CalloutKind::FlowEstablished, 50);
    if (!NT_SUCCESS(status)) return status;
    return RegisterCallout(FlowV6Key, FWPM_LAYER_ALE_FLOW_ESTABLISHED_V6,
        FlowV6Name, FlowFilterV6Name, &FlowV6Id, CalloutKind::FlowEstablished, 60);
}

void Cleanup()
{
    InterlockedExchange(&Unloading, 1);
    KeSetEvent(&WatchdogStopEvent, IO_NO_INCREMENT, FALSE);
    if (WatchdogThreadObject != nullptr)
    {
        KeWaitForSingleObject(WatchdogThreadObject, Executive, KernelMode, FALSE, nullptr);
        ObDereferenceObject(WatchdogThreadObject);
        WatchdogThreadObject = nullptr;
    }

    if (Engine != nullptr) { FwpmEngineClose0(Engine); Engine = nullptr; }

    for (;;)
    {
        UINT64 flowId = 0;
        UINT16 layerId = 0;
        UINT32 calloutId = 0;
        bool found = false;

        KIRQL oldIrql;
        KeAcquireSpinLock(&FlowLock, &oldIrql);
        for (PLIST_ENTRY link = ActiveFlows.Flink; link != &ActiveFlows; link = link->Flink)
        {
            auto* candidate = CONTAINING_RECORD(link, FLOW_ENTRY, Link);
            if (!candidate->ContextRemoved)
            {
                candidate->ContextRemoved = true;
                flowId = candidate->FlowId;
                layerId = candidate->LayerId;
                calloutId = candidate->CalloutId;
                found = true;
                break;
            }
        }
        KeReleaseSpinLock(&FlowLock, oldIrql);

        if (!found) break;
        FwpsFlowRemoveContext0(flowId, layerId, calloutId);
    }

    if (InterlockedCompareExchange(&ActiveFlowContextCount, 0, 0) > 0)
    {
        LARGE_INTEGER timeout;
        timeout.QuadPart = -50000000LL; // 5 seconds
        KeWaitForSingleObject(&NoFlowContextsEvent, Executive, KernelMode, FALSE, &timeout);
    }

    if (CalloutV4Id != 0) { FwpsCalloutUnregisterById0(CalloutV4Id); CalloutV4Id = 0; }
    if (CalloutV6Id != 0) { FwpsCalloutUnregisterById0(CalloutV6Id); CalloutV6Id = 0; }
    if (AuthV4Id != 0) { FwpsCalloutUnregisterById0(AuthV4Id); AuthV4Id = 0; }
    if (AuthV6Id != 0) { FwpsCalloutUnregisterById0(AuthV6Id); AuthV6Id = 0; }
    if (FlowV4Id != 0) { FwpsCalloutUnregisterById0(FlowV4Id); FlowV4Id = 0; }
    if (FlowV6Id != 0) { FwpsCalloutUnregisterById0(FlowV6Id); FlowV6Id = 0; }
    if (RedirectHandle != nullptr) { FwpsRedirectHandleDestroy0(RedirectHandle); RedirectHandle = nullptr; }
    if (ProcessCallbackRegistered)
    {
        PsSetCreateProcessNotifyRoutineEx(ProcessNotify, TRUE);
        ProcessCallbackRegistered = false;
    }
    if (SymbolicLinkCreated)
    {
        UNICODE_STRING link;
        RtlInitUnicodeString(&link, L"\\DosDevices\\AppRoute");
        IoDeleteSymbolicLink(&link);
        SymbolicLinkCreated = false;
    }
    if (ActiveRules != nullptr)
    {
        FreeRuleTable(ActiveRules);
        ActiveRules = nullptr;
    }
    if (RulesLockInitialized)
    {
        ExDeleteResourceLite(&RulesLock);
        RulesLockInitialized = false;
    }
    if (ConfigSlots != nullptr)
    {
        ExFreePoolWithTag(ConfigSlots, PoolTag);
        ConfigSlots = nullptr;
        ConfigCapacity = 0;
        ConfigCount = 0;
    }
    if (ControlDevice != nullptr) { IoDeleteDevice(ControlDevice); ControlDevice = nullptr; }
}

NTSTATUS Dispatch(PDEVICE_OBJECT, PIRP irp)
{
    const auto stack = IoGetCurrentIrpStackLocation(irp);
    NTSTATUS status = STATUS_SUCCESS;
    ULONG_PTR information = 0;
    if (stack->MajorFunction == IRP_MJ_CLEANUP)
    {
        UINT32 revokedPid = 0;
        bool wasTimedOut = false;
        KIRQL oldIrql;
        KeAcquireSpinLock(&ConfigLock, &oldIrql);
        if (RelayWatchdog.Active && RelayWatchdog.OwnerFileObject == stack->FileObject)
        {
            revokedPid = RelayWatchdog.RelayPid;
            wasTimedOut = RelayWatchdog.TimedOut;
            RelayWatchdog.Active = false;
            RelayWatchdog.TimedOut = false;
            RelayWatchdog.OwnerFileObject = nullptr;
        }
        KeReleaseSpinLock(&ConfigLock, oldIrql);

        if (revokedPid != 0)
        {
            RevokeRelayForPid(revokedPid, false);
            if (wasTimedOut)
            {
                // Already counted as a watchdog timeout; avoid double counting as revocation.
                InterlockedDecrement64(&RelayRevocationsCount);
            }
        }
    }
    else if (stack->MajorFunction == IRP_MJ_DEVICE_CONTROL)
    {
        const ULONG code = stack->Parameters.DeviceIoControl.IoControlCode;
        const ULONG inputLength = stack->Parameters.DeviceIoControl.InputBufferLength;
        const ULONG outputLength = stack->Parameters.DeviceIoControl.OutputBufferLength;
        if (code == IOCTL_APP_ROUTE_VERSION && outputLength >= sizeof(APP_ROUTE_VERSION_REPLY))
        {
            auto reply = static_cast<APP_ROUTE_VERSION_REPLY*>(irp->AssociatedIrp.SystemBuffer);
            *reply = { APP_ROUTE_MAGIC, APP_ROUTE_ABI_VERSION, sizeof(APP_ROUTE_VERSION_REPLY) };
            information = sizeof(*reply);
        }
        else if (code == IOCTL_APP_ROUTE_CONFIG && inputLength == sizeof(APP_ROUTE_CONFIG_REQUEST))
        {
            const auto request = static_cast<const APP_ROUTE_CONFIG_REQUEST*>(irp->AssociatedIrp.SystemBuffer);
            status = SetConfiguration(*request);
        }
        else if (code == IOCTL_APP_ROUTE_SNAPSHOT)
        {
            status = SetSnapshot(irp->AssociatedIrp.SystemBuffer, inputLength);
        }
        else if (code == IOCTL_APP_ROUTE_SET_RULES)
        {
            status = SetRules(irp->AssociatedIrp.SystemBuffer, inputLength);
        }
        else if (code == IOCTL_APP_ROUTE_CLEAR && inputLength == 0)
        {
            ClearAll();
        }
        else if (code == IOCTL_APP_ROUTE_STATUS && outputLength >= sizeof(APP_ROUTE_STATUS_REPLY))
        {
            auto reply = static_cast<APP_ROUTE_STATUS_REPLY*>(irp->AssociatedIrp.SystemBuffer);
            QueryStatus(reply);
            information = sizeof(*reply);
        }
        else if (code == IOCTL_APP_ROUTE_REGISTER_RELAY &&
                 inputLength == sizeof(APP_ROUTE_RELAY_REGISTER_REQUEST))
        {
            const auto request =
                static_cast<const APP_ROUTE_RELAY_REGISTER_REQUEST*>(irp->AssociatedIrp.SystemBuffer);
            status = RegisterRelay(*request, stack->FileObject);
        }
        else if (code == IOCTL_APP_ROUTE_HEARTBEAT &&
                 inputLength == sizeof(APP_ROUTE_HEARTBEAT_REQUEST))
        {
            const auto request =
                static_cast<const APP_ROUTE_HEARTBEAT_REQUEST*>(irp->AssociatedIrp.SystemBuffer);
            status = HandleHeartbeat(*request, stack->FileObject);
        }
        else status = STATUS_INVALID_DEVICE_REQUEST;
    }
    irp->IoStatus.Status = status;
    irp->IoStatus.Information = information;
    IoCompleteRequest(irp, IO_NO_INCREMENT);
    return status;
}

void Unload(PDRIVER_OBJECT)
{
    Cleanup();
}
}

extern "C" NTSTATUS DriverEntry(PDRIVER_OBJECT driver, PUNICODE_STRING)
{
    KeInitializeSpinLock(&ConfigLock);
    KeInitializeSpinLock(&FlowLock);
    InitializeListHead(&ActiveFlows);
    KeInitializeEvent(&NoFlowContextsEvent, NotificationEvent, TRUE);
    KeInitializeEvent(&WatchdogStopEvent, NotificationEvent, FALSE);

    NTSTATUS status = ExInitializeResourceLite(&RulesLock);
    if (!NT_SUCCESS(status)) return status;
    RulesLockInitialized = true;

    ConfigSlots = AllocateSlots(APP_ROUTE_INITIAL_CAPACITY);
    if (ConfigSlots == nullptr) { Cleanup(); return STATUS_INSUFFICIENT_RESOURCES; }
    ConfigCapacity = APP_ROUTE_INITIAL_CAPACITY;
    ConfigCount = 0;

    driver->DriverUnload = Unload;
    driver->MajorFunction[IRP_MJ_CREATE] = Dispatch;
    driver->MajorFunction[IRP_MJ_CLEANUP] = Dispatch;
    driver->MajorFunction[IRP_MJ_CLOSE] = Dispatch;
    driver->MajorFunction[IRP_MJ_DEVICE_CONTROL] = Dispatch;

    UNICODE_STRING name;
    UNICODE_STRING sddl;
    RtlInitUnicodeString(&name, L"\\Device\\AppRoute");
    RtlInitUnicodeString(&sddl, L"D:P(A;;GA;;;SY)(A;;GA;;;BA)");
    status = IoCreateDeviceSecure(driver, 0, &name, APP_ROUTE_DEVICE_TYPE,
        FILE_DEVICE_SECURE_OPEN, FALSE, &sddl, &DeviceClass, &ControlDevice);
    if (!NT_SUCCESS(status)) { Cleanup(); return status; }
    ControlDevice->Flags |= DO_BUFFERED_IO;

    UNICODE_STRING link;
    RtlInitUnicodeString(&link, L"\\DosDevices\\AppRoute");
    status = IoCreateSymbolicLink(&link, &name);
    if (!NT_SUCCESS(status)) { Cleanup(); return status; }
    SymbolicLinkCreated = true;

    status = PsSetCreateProcessNotifyRoutineEx(ProcessNotify, FALSE);
    if (!NT_SUCCESS(status)) { Cleanup(); return status; }
    ProcessCallbackRegistered = true;

    status = InstallWfp();
    if (!NT_SUCCESS(status)) { Cleanup(); return status; }

    HANDLE threadHandle = nullptr;
    status = PsCreateSystemThread(&threadHandle, THREAD_ALL_ACCESS, nullptr, nullptr, nullptr,
        WatchdogThreadProc, nullptr);
    if (!NT_SUCCESS(status)) { Cleanup(); return status; }
    status = ObReferenceObjectByHandle(threadHandle, THREAD_ALL_ACCESS, *PsThreadType, KernelMode,
        reinterpret_cast<PVOID*>(&WatchdogThreadObject), nullptr);
    ZwClose(threadHandle);
    if (!NT_SUCCESS(status)) { Cleanup(); return status; }

    ControlDevice->Flags &= ~DO_DEVICE_INITIALIZING;
    return STATUS_SUCCESS;
}
