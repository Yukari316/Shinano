export type ScopeKind = 'group' | 'private'

export interface Scope {
  ids: number[]
}

export interface Scopes {
  group: Scope
  private: Scope
}

export interface ScopeCandidate {
  id: number
  name: string | null
}

export interface ModelSettings {
  model: string
  effort: string
  allowedEfforts: string[]
  hasApiKey: boolean
  systemPrompt: string
}

export interface ModelOption {
  id: string
  displayName: string
  description: string
  thinking: boolean | null
  allowedEfforts: string[]
}

export interface UsageMetrics {
  requestCount: number
  successCount: number
  failedCount: number
  promptTokens: number
  cachedTokens: number
  candidatesTokens: number
  thoughtsTokens: number
  totalTokens: number
  cacheHitRate: number
  costUsd: number
}

export interface ModelUsageRow {
  model: string
  metrics: UsageMetrics
}

export interface DailyUsageRow {
  date: string
  metrics: UsageMetrics
}

export interface UsageSummary {
  days: number
  totals: UsageMetrics
  byModel: ModelUsageRow[]
  daily: DailyUsageRow[]
}

export type AgentSessionScope = 'group' | 'private'

export interface AgentToolItem {
  name: string
  displayName: string
  description: string
  version: string
  pluginId: string
  pluginName: string
  pluginEnabled: boolean
  hostEnabled: boolean
  isReadOnly: boolean
  allowedSessions: AgentSessionScope[]
}

export interface AgentToolsState {
  toolCallEnabled: boolean
  enabledTools: AgentToolItem[]
  availableToAdd: AgentToolItem[]
}

export interface SandboxSettings {
  enabled: boolean
  maxConcurrentSandboxes: number
  memoryLimitMb: number
  vfsQuotaMb: number
  execTimeoutSeconds: number
  enableL3: boolean
  allowNetwork: boolean
  blockPrivateNetworks: boolean
  proxyUrl: string
  denyCidrs: string[]
  allowCidrs: string[]
  denyDomains: string[]
  allowDomains: string[]
  nativeLibraryPath: string
  wasmAssetsPath: string
  nativeLibraryFound: boolean
  wasmAssetsFound: boolean
  activeSessions: number
  lastError: string | null
  nativeVersion?: string | null
  nativeTarget?: string | null
  nativeBuildProfile?: string | null
  nativeGitSha?: string | null
}

export interface SpeechSettings {
  enabled: boolean
  baseUrl: string
  defaultModel: string
  defaultVoice: string
  responseFormat: string
  speed: number
  maxCharacters: number
  timeoutSeconds: number
  allowVoiceClone: boolean
}

export interface SpeechTestResult {
  healthy: boolean
  message: string
  detail: string
}

export interface SpeechVoiceItem {
  id: string
  name: string
  model: string
  taskMode: string
  description: string
}

export interface SpeechVoicesPage {
  total: number
  offset: number
  limit: number
  models: string[]
  items: SpeechVoiceItem[]
}

export interface OutboundSettings {
  maxMessagesPerTurn: number
  maxFilesPerTurn: number
  maxFileSizeMb: number
  shortPlainTextThreshold: number
}
