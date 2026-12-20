<script setup lang="ts">
import { PhArrowsClockwise, PhMagnifyingGlass, PhPencilSimple, PhPlugsConnected, PhPlus, PhTrash, PhX } from '@phosphor-icons/vue'
import { type ApiResult, callApi, jsonBody, type PluginPageContext } from '@shinano/plugin-sdk'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import type {
  AgentSessionScope,
  AgentToolItem,
  AgentToolsState,
  ModelOption,
  ModelSettings,
  OutboundSettings,
  SandboxSettings,
  ScopeCandidate,
  ScopeKind,
  Scopes,
  SpeechSettings,
  SpeechTestResult,
  SpeechVoiceItem,
  SpeechVoicesPage,
  UsageSummary
} from './types'

const props = defineProps<{ context: PluginPageContext }>()

const USAGE_RANGES: { label: string; days: number }[] = [
  { label: '今日', days: 1 },
  { label: '近 7 天', days: 7 },
  { label: '近 30 天', days: 30 },
  { label: '全部', days: 0 }
]
const SCOPE_KINDS: ScopeKind[] = ['group', 'private']
const SCOPE_LABEL: Record<ScopeKind, { title: string; noun: string }> = {
  group: { title: '群聊', noun: '群' },
  private: { title: '私聊', noun: '好友' }
}

const EFFORT_LABELS: Record<string, string> = {
  default: '默认（由模型决定）',
  minimal: 'Minimal（极低）',
  low: 'Low（低）',
  medium: 'Medium（中）',
  high: 'High（高）',
  xhigh: 'XHigh（极高）'
}

const ALL_EFFORTS = ['default', 'minimal', 'low', 'medium', 'high', 'xhigh']
const SESSION_SCOPE_LABELS: Record<AgentSessionScope, string> = {
  group: '群聊',
  private: '私聊'
}

const SYSTEM_PROMPT_MAX_LENGTH = 8000
const error = ref('')
const notice = ref('')
const usageDays = ref(30)
const usage = ref<UsageSummary | null>(null)
const usageLoading = ref(false)
const usageDetailModal = ref<'model' | 'daily' | null>(null)
const modelSettings = ref<ModelSettings | null>(null)
const selectedModel = ref('gemini-4-hydrogen')
const selectedEffort = ref('medium')
const modelFilter = ref('')
const models = ref<ModelOption[]>([])
const modelsLoading = ref(false)
const modelSaving = ref(false)
const promptModalOpen = ref(false)
const promptDraft = ref('')
const promptSaving = ref(false)

const scopes = ref<Scopes | null>(null)
const scopeEditing = ref<ScopeKind | null>(null)
const scopeSelected = ref<number[]>([])
const scopeCandidates = ref<ScopeCandidate[]>([])
const scopeLoading = ref(false)
const scopeFilter = ref('')

const toolsState = ref<AgentToolsState | null>(null)
const toolsLoading = ref(false)
const toolsSaving = ref(false)
const toolModalOpen = ref(false)
const toolFilter = ref('')

// 沙箱与网络策略状态
const sandbox = ref<SandboxSettings | null>(null)
const sandboxSaving = ref(false)
const denyCidrInput = ref('')
const allowCidrInput = ref('')
const denyDomainInput = ref('')
const allowDomainInput = ref('')

// GPT-SoVITS 语音合成状态与带搜索音色选择对话框
const SPEECH_FORMATS = ['mp3', 'wav', 'ogg', 'opus', 'flac', 'aac']
const VOICE_PAGE_SIZE = 25
const speech = ref<SpeechSettings | null>(null)
const speechSaving = ref(false)
const speechTesting = ref(false)
const speechTestResult = ref<SpeechTestResult | null>(null)
const voiceModalOpen = ref(false)
const voiceQuery = ref('')
const voiceModelFilter = ref('')
const voiceOffset = ref(0)
const voiceLoading = ref(false)
const voiceError = ref('')
const voicePage = ref<SpeechVoicesPage | null>(null)
let voiceSearchTimer: ReturnType<typeof setTimeout> | null = null

// 富媒体出站配额状态
const outbound = ref<OutboundSettings | null>(null)
const outboundSaving = ref(false)

const matchedModel = computed(() =>
  models.value.find((item) => item.id.toLowerCase() === normalizeModelId(selectedModel.value).toLowerCase()) ?? null
)

const filteredModels = computed(() => {
  const keyword = modelFilter.value.trim().toLowerCase()
  if (!keyword) return models.value
  return models.value.filter(
    (item) => item.id.toLowerCase().includes(keyword) || item.displayName.toLowerCase().includes(keyword)
  )
})

// 档位规则只在后端维护：模型列表与已保存的设置都带有后端给出的档位；手动输入的新模型列出全部档位，保存时由后端校正。
const allowedEfforts = computed(() => {
  if (matchedModel.value) return matchedModel.value.allowedEfforts
  const saved = modelSettings.value
  if (saved && normalizeModelId(selectedModel.value).toLowerCase() === saved.model.toLowerCase()) return saved.allowedEfforts
  return ALL_EFFORTS
})

const filteredCandidates = computed(() => {
  const keyword = scopeFilter.value.trim()
  return keyword
    ? scopeCandidates.value.filter((candidate) => String(candidate.id).includes(keyword) || (candidate.name ?? '').includes(keyword))
    : scopeCandidates.value
})

const filteredAvailableTools = computed(() => {
  const list = toolsState.value?.availableToAdd ?? []
  const keyword = toolFilter.value.trim().toLowerCase()
  if (!keyword) return list
  return list.filter(
    (item) =>
      item.name.toLowerCase().includes(keyword) ||
      item.displayName.toLowerCase().includes(keyword) ||
      item.description.toLowerCase().includes(keyword) ||
      item.pluginName.toLowerCase().includes(keyword)
  )
})

watch(allowedEfforts, (allowed) => {
  if (allowed.length === 0) {
    selectedEffort.value = ''
    return
  }
  if (!allowed.includes(selectedEffort.value)) {
    selectedEffort.value = allowed.includes('medium') ? 'medium' : (allowed[0] ?? '')
  }
})

function normalizeModelId(value: string): string {
  const trimmed = value.trim()
  return trimmed.toLowerCase().startsWith('models/') ? trimmed.slice('models/'.length) : trimmed
}

async function call<T>(path: string, init?: RequestInit): Promise<ApiResult<T>> {
  const result = await callApi<T>(props.context, path, init)
  if (result.error) error.value = result.error
  return result
}

async function loadUsage(days = usageDays.value) {
  usageDays.value = days
  usageLoading.value = true
  const result = await call<UsageSummary>(`/usage?days=${days}`)
  usageLoading.value = false
  if (result.ok) usage.value = result.body
}

function formatNumber(value: number): string {
  return value.toLocaleString('zh-CN')
}

function formatUsd(value: number): string {
  if (value === 0) return '$0.0000'
  if (value < 0.01) return `$${value.toFixed(5)}`
  return `$${value.toFixed(4)}`
}

function formatRate(rate: number, promptTokens: number): string {
  return promptTokens > 0 ? `${(rate * 100).toFixed(1)}%` : '—'
}

const usageRangeLabel = computed(() => USAGE_RANGES.find((item) => item.days === usageDays.value)?.label ?? `近 ${usageDays.value} 天`)

async function loadModelSettings() {
  const result = await call<ModelSettings>('/model')
  if (result.ok && result.body) {
    modelSettings.value = result.body
    selectedModel.value = result.body.model
    selectedEffort.value = result.body.effort
  }
}

async function fetchModels() {
  error.value = ''
  notice.value = ''
  modelsLoading.value = true
  const result = await call<ModelOption[]>('/models')
  modelsLoading.value = false
  if (result.ok) {
    models.value = result.body ?? []
    if (modelSettings.value && !modelSettings.value.hasApiKey) {
      modelSettings.value = { ...modelSettings.value, hasApiKey: true }
    }
    notice.value = `已拉取 ${models.value.length} 个可用模型`
  }
}

async function saveModel() {
  error.value = ''
  notice.value = ''
  const model = normalizeModelId(selectedModel.value)
  if (!model) {
    error.value = '请输入或选择一个模型名称'
    return
  }
  modelSaving.value = true
  const result = await call<ModelSettings>('/model', jsonBody('PUT', {
    model,
    effort: selectedEffort.value,
    thinking: matchedModel.value?.thinking ?? null
  }))
  modelSaving.value = false
  if (result.ok && result.body) {
    modelSettings.value = result.body
    selectedModel.value = result.body.model
    selectedEffort.value = result.body.effort
    notice.value = '模型与思考深度已保存，立即生效'
  }
}

function openSystemPromptModal() {
  error.value = ''
  notice.value = ''
  promptDraft.value = modelSettings.value?.systemPrompt ?? ''
  promptModalOpen.value = true
}

async function saveSystemPrompt() {
  error.value = ''
  notice.value = ''
  if (promptDraft.value.trim().length > SYSTEM_PROMPT_MAX_LENGTH) {
    error.value = `系统提示词不能超过 ${SYSTEM_PROMPT_MAX_LENGTH} 字`
    return
  }
  promptSaving.value = true
  const result = await call<ModelSettings>('/system-prompt', jsonBody('PUT', {
    systemPrompt: promptDraft.value
  }))
  promptSaving.value = false
  if (result.ok && result.body) {
    modelSettings.value = result.body
    promptModalOpen.value = false
    notice.value = result.body.systemPrompt ? '系统提示词已保存，立即生效' : '系统提示词已清空，立即生效'
  }
}

function describeSystemPrompt(): string {
  const prompt = modelSettings.value?.systemPrompt ?? ''
  if (!prompt) return '未设置'
  const firstLine = prompt.split('\n').find((line) => line.trim().length > 0)?.trim() ?? ''
  const preview = firstLine.length > 36 ? `${firstLine.slice(0, 36)}…` : firstLine
  return `已设置（${prompt.length} 字）· ${preview}`
}

async function refreshScopes() {
  const result = await call<Scopes>('/scope')
  if (result.ok) scopes.value = result.body
}

async function openScope(kind: ScopeKind) {
  error.value = ''
  notice.value = ''
  const current = scopes.value?.[kind]
  scopeEditing.value = kind
  scopeSelected.value = current ? [...current.ids] : []
  scopeCandidates.value = []
  scopeFilter.value = ''
  scopeLoading.value = true
  const result = await call<ScopeCandidate[]>(`/scope/${kind}/candidates`)
  scopeLoading.value = false
  if (result.ok) scopeCandidates.value = result.body ?? []
}

function toggleScopeSelected(id: number, checked: boolean) {
  scopeSelected.value = checked
    ? [...new Set([...scopeSelected.value, id])]
    : scopeSelected.value.filter((item) => item !== id)
}

async function saveScope() {
  if (!scopeEditing.value) return
  error.value = ''
  notice.value = ''
  scopeLoading.value = true
  const result = await call<void>(`/scope/${scopeEditing.value}`, jsonBody('PUT', { ids: scopeSelected.value }))
  scopeLoading.value = false
  if (!result.ok) return
  scopeEditing.value = null
  notice.value = '响应白名单已保存，立即生效'
  await refreshScopes()
}

function describeScope(kind: ScopeKind): string {
  const scope = scopes.value?.[kind]
  if (!scope) return '加载中'
  const noun = SCOPE_LABEL[kind].noun
  return scope.ids.length === 0 ? '空白名单（全部不响应）' : `白名单 · ${scope.ids.length} 个${noun}`
}

async function loadTools() {
  toolsLoading.value = true
  const result = await call<AgentToolsState>('/tools')
  toolsLoading.value = false
  if (result.ok && result.body) toolsState.value = result.body
}

async function toggleToolCallEnabled(enabled: boolean) {
  error.value = ''
  notice.value = ''
  toolsSaving.value = true
  const result = await call<AgentToolsState>('/tools/enabled', jsonBody('PUT', { enabled }))
  toolsSaving.value = false
  if (result.ok && result.body) {
    toolsState.value = result.body
    notice.value = enabled ? '已开启 Tool Call，立即生效' : '已关闭 Tool Call，立即生效'
  }
}

async function setToolEnabled(tool: AgentToolItem, enabled: boolean) {
  error.value = ''
  notice.value = ''
  toolsSaving.value = true
  const result = await call<AgentToolsState>(
    `/tools/item/${encodeURIComponent(tool.name)}`,
    jsonBody('PUT', { enabled })
  )
  toolsSaving.value = false
  if (result.ok && result.body) {
    toolsState.value = result.body
    notice.value = enabled ? `已添加工具「${tool.displayName}」，立即生效` : `已移除工具「${tool.displayName}」，立即生效`
  }
}

async function openAddToolModal() {
  error.value = ''
  notice.value = ''
  toolFilter.value = ''
  toolModalOpen.value = true
  await loadTools()
}

function formatSessionScope(scope: AgentSessionScope): string {
  return SESSION_SCOPE_LABELS[scope] ?? scope
}

// ==================== 沙箱与网络策略 ====================

async function loadSandboxSettings() {
  const result = await call<SandboxSettings>('/sandbox')
  if (result.ok && result.body) sandbox.value = result.body
}

function addSandboxRule(listKey: 'denyCidrs' | 'allowCidrs' | 'denyDomains' | 'allowDomains') {
  if (!sandbox.value) return
  const inputMap = {
    denyCidrs: denyCidrInput,
    allowCidrs: allowCidrInput,
    denyDomains: denyDomainInput,
    allowDomains: allowDomainInput
  }
  const inputRef = inputMap[listKey]
  const raw = inputRef.value.trim()
  if (!raw) return
  if (!sandbox.value[listKey].includes(raw)) {
    sandbox.value = {
      ...sandbox.value,
      [listKey]: [...sandbox.value[listKey], raw]
    }
  }
  inputRef.value = ''
}

function removeSandboxRule(listKey: 'denyCidrs' | 'allowCidrs' | 'denyDomains' | 'allowDomains', item: string) {
  if (!sandbox.value) return
  sandbox.value = {
    ...sandbox.value,
    [listKey]: sandbox.value[listKey].filter((entry) => entry !== item)
  }
}

async function saveSandboxSettings() {
  if (!sandbox.value) return
  error.value = ''
  notice.value = ''
  sandboxSaving.value = true
  const s = sandbox.value
  const result = await call<SandboxSettings>('/sandbox', jsonBody('PUT', {
    enabled: s.enabled,
    maxConcurrentSandboxes: Number(s.maxConcurrentSandboxes),
    memoryLimitMb: Number(s.memoryLimitMb),
    vfsQuotaMb: Number(s.vfsQuotaMb),
    execTimeoutSeconds: Number(s.execTimeoutSeconds),
    enableL3: s.enableL3,
    allowNetwork: s.allowNetwork,
    blockPrivateNetworks: s.blockPrivateNetworks,
    proxyUrl: s.proxyUrl,
    denyCidrs: s.denyCidrs,
    allowCidrs: s.allowCidrs,
    denyDomains: s.denyDomains,
    allowDomains: s.allowDomains,
    nativeLibraryPath: s.nativeLibraryPath,
    wasmAssetsPath: s.wasmAssetsPath
  }))
  sandboxSaving.value = false
  if (result.ok && result.body) {
    sandbox.value = result.body
    notice.value = '沙箱与网络策略已保存，立即生效'
  }
}

// ==================== 语音合成（GPT-SoVITS） ====================

async function loadSpeechSettings() {
  const result = await call<SpeechSettings>('/speech')
  if (result.ok && result.body) speech.value = result.body
}

async function saveSpeechSettings() {
  if (!speech.value) return
  error.value = ''
  notice.value = ''
  speechSaving.value = true
  const sp = speech.value
  const result = await call<SpeechSettings>('/speech', jsonBody('PUT', {
    enabled: sp.enabled,
    baseUrl: sp.baseUrl,
    defaultModel: sp.defaultModel,
    defaultVoice: sp.defaultVoice,
    responseFormat: sp.responseFormat,
    speed: Number(sp.speed),
    maxCharacters: Number(sp.maxCharacters),
    timeoutSeconds: Number(sp.timeoutSeconds),
    allowVoiceClone: sp.allowVoiceClone
  }))
  speechSaving.value = false
  if (result.ok && result.body) {
    speech.value = result.body
    notice.value = '语音合成设置已保存，立即生效'
  }
}

async function testSpeechConnection() {
  if (!speech.value) return
  error.value = ''
  notice.value = ''
  speechTesting.value = true
  speechTestResult.value = null
  const result = await call<SpeechTestResult>('/speech/test', jsonBody('POST', { baseUrl: speech.value.baseUrl }))
  speechTesting.value = false
  if (result.ok && result.body) speechTestResult.value = result.body
}

async function loadSpeechVoices(forceRefresh = false) {
  if (!speech.value) return
  voiceLoading.value = true
  voiceError.value = ''
  const params = new URLSearchParams({
    query: voiceQuery.value.trim(),
    model: voiceModelFilter.value.trim(),
    offset: String(voiceOffset.value),
    limit: String(VOICE_PAGE_SIZE),
    refresh: forceRefresh ? 'true' : 'false',
    baseUrl: speech.value.baseUrl.trim()
  })
  const result = await callApi<SpeechVoicesPage>(props.context, `/speech/voices?${params.toString()}`)
  voiceLoading.value = false
  if (result.ok && result.body) {
    voicePage.value = result.body
  } else {
    voiceError.value = result.error || '拉取音色列表失败'
  }
}

async function openVoicePickerModal() {
  if (!speech.value) return
  voiceError.value = ''
  voiceQuery.value = ''
  voiceModelFilter.value = ''
  voiceOffset.value = 0
  voiceModalOpen.value = true
  await loadSpeechVoices(false)
}

function scheduleVoiceSearch() {
  if (voiceSearchTimer) clearTimeout(voiceSearchTimer)
  voiceOffset.value = 0
  voiceSearchTimer = setTimeout(() => {
    void loadSpeechVoices(false)
  }, 220)
}

function selectVoiceItem(item: SpeechVoiceItem) {
  if (!speech.value) return
  speech.value = {
    ...speech.value,
    defaultVoice: item.id,
    defaultModel: item.model || speech.value.defaultModel || 'default'
  }
  voiceModalOpen.value = false
}

const voiceTotalPages = computed(() => {
  const total = voicePage.value?.total ?? 0
  return Math.max(1, Math.ceil(total / VOICE_PAGE_SIZE))
})

const voiceCurrentPage = computed(() => Math.floor(voiceOffset.value / VOICE_PAGE_SIZE) + 1)

async function goToVoicePage(delta: number) {
  const nextPage = Math.min(Math.max(1, voiceCurrentPage.value + delta), voiceTotalPages.value)
  voiceOffset.value = (nextPage - 1) * VOICE_PAGE_SIZE
  await loadSpeechVoices(false)
}

// ==================== 富媒体出站配额 ====================

async function loadOutboundSettings() {
  const result = await call<OutboundSettings>('/outbound')
  if (result.ok && result.body) outbound.value = result.body
}

async function saveOutboundSettings() {
  if (!outbound.value) return
  error.value = ''
  notice.value = ''
  outboundSaving.value = true
  const ob = outbound.value
  const result = await call<OutboundSettings>('/outbound', jsonBody('PUT', {
    maxMessagesPerTurn: Number(ob.maxMessagesPerTurn),
    maxFilesPerTurn: Number(ob.maxFilesPerTurn),
    maxFileSizeMb: Number(ob.maxFileSizeMb),
    shortPlainTextThreshold: Number(ob.shortPlainTextThreshold)
  }))
  outboundSaving.value = false
  if (result.ok && result.body) {
    outbound.value = result.body
    notice.value = '出站与多媒体配额已保存，立即生效'
  }
}

async function onSecretsUpdated(event: Event) {
  const detail = (event as CustomEvent<{ pluginId?: string }>).detail
  if (detail?.pluginId && detail.pluginId !== props.context.pluginId) return
  const hadKey = modelSettings.value?.hasApiKey ?? false
  await loadModelSettings()
  if (!hadKey && modelSettings.value?.hasApiKey && models.value.length === 0) {
    await fetchModels()
    notice.value = ''
  }
}

onMounted(async () => {
  window.addEventListener('shinano:plugin-secrets-updated', onSecretsUpdated)
  await Promise.all([
    loadUsage(),
    loadModelSettings(),
    refreshScopes(),
    loadTools(),
    loadSandboxSettings(),
    loadSpeechSettings(),
    loadOutboundSettings()
  ])
  if (modelSettings.value?.hasApiKey) {
    await fetchModels()
    notice.value = ''
  }
})

onBeforeUnmount(() => {
  window.removeEventListener('shinano:plugin-secrets-updated', onSecretsUpdated)
  if (voiceSearchTimer) clearTimeout(voiceSearchTimer)
})
</script>

<template>
  <div class="flex flex-col gap-6">
    <div v-if="error" role="alert" class="alert alert-error text-sm">{{ error }}</div>
    <div v-if="notice" role="status" class="alert alert-success text-sm">{{ notice }}</div>

    <section class="flex flex-col gap-3">
      <div class="flex flex-wrap items-center gap-2">
        <h3 class="font-semibold">用量统计</h3>
        <div class="join ml-auto" role="group" aria-label="统计范围">
          <button
            v-for="range in USAGE_RANGES"
            :key="range.days"
            class="btn join-item btn-xs"
            :class="{ 'btn-active': usageDays === range.days }"
            :disabled="usageLoading"
            @click="loadUsage(range.days)"
          >
            {{ range.label }}
          </button>
        </div>
        <button
          v-if="usage && (usage.byModel.length > 0 || usage.daily.length > 0)"
          class="btn btn-xs"
          @click="usageDetailModal = usage.byModel.length > 0 ? 'model' : 'daily'"
        >
          查看明细
        </button>
        <button class="btn btn-ghost btn-xs btn-square" aria-label="刷新用量统计" :disabled="usageLoading" @click="loadUsage()">
          <PhArrowsClockwise class="size-4" :class="{ 'animate-spin': usageLoading }" />
        </button>
      </div>

      <div v-if="usage" class="stats stats-vertical lg:stats-horizontal w-full border border-base-300 bg-base-100">
        <div class="stat">
          <div class="stat-title">估算成本（USD）</div>
          <div class="stat-value text-2xl tabular-nums">{{ formatUsd(usage.totals.costUsd) }}</div>
          <div class="stat-desc">按内置公开单价估算</div>
        </div>
        <div class="stat">
          <div class="stat-title">请求数</div>
          <div class="stat-value text-2xl tabular-nums">{{ formatNumber(usage.totals.requestCount) }}</div>
          <div class="stat-desc tabular-nums">成功 {{ formatNumber(usage.totals.successCount) }} · 失败 {{ formatNumber(usage.totals.failedCount) }}</div>
        </div>
        <div class="stat">
          <div class="stat-title">Token 消耗</div>
          <div class="stat-value text-2xl tabular-nums">{{ formatNumber(usage.totals.totalTokens) }}</div>
          <div class="stat-desc tabular-nums">
            输入 {{ formatNumber(usage.totals.promptTokens) }} · 输出 {{ formatNumber(usage.totals.candidatesTokens) }}<template v-if="usage.totals.thoughtsTokens > 0"> · 思考 {{ formatNumber(usage.totals.thoughtsTokens) }}</template>
          </div>
        </div>
        <div class="stat">
          <div class="stat-title">缓存命中率</div>
          <div class="stat-value text-2xl tabular-nums">{{ formatRate(usage.totals.cacheHitRate, usage.totals.promptTokens) }}</div>
          <div class="stat-desc tabular-nums">命中 {{ formatNumber(usage.totals.cachedTokens) }} / 输入 {{ formatNumber(usage.totals.promptTokens) }}</div>
        </div>
      </div>
    </section>

    <section class="flex flex-col gap-3">
      <div class="flex flex-wrap items-center gap-2">
        <h3 class="font-semibold">模型与思考深度（Effort）</h3>
        <button class="btn btn-sm ml-auto" :disabled="modelsLoading" @click="fetchModels">
          <PhArrowsClockwise class="size-4" :class="{ 'animate-spin': modelsLoading }" />拉取可用模型
        </button>
      </div>
      <p v-if="modelSettings && !modelSettings.hasApiKey" class="text-sm text-warning">
        尚未配置 Gemini API Key，请先在上方「机密」卡片填写并保存后再拉取模型列表。
      </p>

      <div class="grid gap-4 md:grid-cols-2">
        <div class="flex flex-col gap-2">
          <label class="text-sm font-medium" for="gemini-model-input">模型名称（可选择或手动输入）</label>
          <input
            id="gemini-model-input"
            v-model="selectedModel"
            class="input input-sm w-full font-mono"
            placeholder="例如 gemini-4-hydrogen"
          />
          <template v-if="models.length > 0">
            <input
              v-model="modelFilter"
              class="input input-xs w-full"
              placeholder="筛选已拉取的模型"
              aria-label="筛选已拉取的模型"
            />
            <select
              class="select select-sm w-full font-mono"
              :value="matchedModel?.id ?? ''"
              aria-label="从 API 模型列表选择"
              @change="selectedModel = ($event.target as HTMLSelectElement).value || selectedModel"
            >
              <option value="">-- 从已拉取的 {{ filteredModels.length }} 个模型中选择 --</option>
              <option v-for="option in filteredModels" :key="option.id" :value="option.id">
                {{ option.id }}{{ option.displayName && option.displayName !== option.id ? `（${option.displayName}）` : '' }}
              </option>
            </select>
          </template>
          <p v-if="matchedModel?.description" class="text-xs opacity-70">{{ matchedModel.description }}</p>
        </div>

        <div class="flex flex-col gap-2">
          <label class="text-sm font-medium" for="gemini-effort-select">思考深度（Effort）</label>
          <select
            v-if="allowedEfforts.length > 0"
            id="gemini-effort-select"
            v-model="selectedEffort"
            class="select select-sm w-full"
          >
            <option v-for="effort in allowedEfforts" :key="effort" :value="effort">
              {{ EFFORT_LABELS[effort] ?? effort }}
            </option>
          </select>
          <p v-else class="rounded-box bg-base-200 px-3 py-2 text-sm opacity-70">
            当前模型不支持思考深度配置，请求时将不传递思考参数。
          </p>
          <p class="text-xs opacity-70">
            可选档位根据模型能力自动更新；切换模型时会自动校正不兼容的档位，手动输入的模型保存时由后端校正。
          </p>
        </div>
      </div>

      <div class="flex items-center gap-3">
        <button class="btn btn-primary btn-sm" :disabled="modelSaving" @click="saveModel">
          <span v-if="modelSaving" class="loading loading-spinner loading-xs"></span>保存模型设置
        </button>
        <span v-if="modelSettings" class="text-xs opacity-60 font-mono">
          当前生效：{{ modelSettings.model }}{{ modelSettings.effort ? ` · ${modelSettings.effort}` : '' }}
        </span>
      </div>

      <div class="flex flex-wrap items-center gap-3 rounded-box bg-base-200 px-4 py-3 text-sm">
        <span class="font-medium">系统提示词</span>
        <span class="min-w-0 flex-1 truncate opacity-70">{{ describeSystemPrompt() }}</span>
        <button class="btn btn-ghost btn-xs ml-auto" @click="openSystemPromptModal">
          <PhPencilSimple class="size-4" />编辑
        </button>
      </div>
    </section>

    <section class="flex flex-col gap-3">
      <h3 class="font-semibold">响应范围（白名单）</h3>
      <p class="text-sm opacity-70">
        仅支持白名单模式：空名单默认不做任何响应；私聊仅限好友私聊（忽略临时会话），对 Bot Super User 同样生效。保存立即生效。
      </p>
      <div class="flex flex-col gap-2">
        <div
          v-for="kind in SCOPE_KINDS"
          :key="kind"
          class="flex flex-wrap items-center gap-3 rounded-box bg-base-200 px-4 py-3 text-sm"
        >
          <span class="font-medium">{{ SCOPE_LABEL[kind].title }}</span>
          <span class="opacity-70">{{ describeScope(kind) }}</span>
          <button class="btn btn-ghost btn-xs ml-auto" @click="openScope(kind)">
            <PhPencilSimple class="size-4" />修改
          </button>
        </div>
      </div>
    </section>

    <section class="flex flex-col gap-3">
      <div class="flex flex-wrap items-center gap-2">
        <h3 class="font-semibold">Agent 工具（Tool Call）</h3>
        <label v-if="toolsState" class="ml-auto flex cursor-pointer items-center gap-2 text-sm">
          <span class="opacity-70">启用 Tool Call</span>
          <input
            type="checkbox"
            class="toggle toggle-sm toggle-primary"
            :checked="toolsState.toolCallEnabled"
            :disabled="toolsSaving"
            @change="toggleToolCallEnabled(($event.target as HTMLInputElement).checked)"
          />
        </label>
        <button class="btn btn-sm" :disabled="toolsSaving" @click="openAddToolModal">
          <PhPlus class="size-4" />添加工具
          <span v-if="toolsState && toolsState.availableToAdd.length > 0" class="badge badge-xs badge-ghost tabular-nums">
            {{ toolsState.availableToAdd.length }}
          </span>
        </button>
        <button class="btn btn-ghost btn-xs btn-square" aria-label="刷新工具列表" :disabled="toolsLoading" @click="loadTools">
          <PhArrowsClockwise class="size-4" :class="{ 'animate-spin': toolsLoading }" />
        </button>
      </div>
      <p class="text-sm opacity-70">
        此处管理 Gemini 自身选用的工具：只读工具首次发现时自动启用，有副作用的工具须手动添加；手动移除后不会再次自动启用。工具的全局启停与使用总览可在左侧「Agent 工具」页管理。
      </p>
      <p v-if="toolsState && !toolsState.toolCallEnabled" class="text-xs text-warning">
        Tool Call 总开关已关闭，当前不会向模型暴露下方工具。
      </p>

      <div v-if="toolsState && toolsState.enabledTools.length > 0" class="flex flex-col gap-2.5">
        <div
          v-for="tool in toolsState.enabledTools"
          :key="tool.name"
          class="flex items-start justify-between gap-4 rounded-box bg-base-200 px-4 py-3 text-sm"
          :class="{ 'opacity-65': !tool.pluginEnabled || !tool.hostEnabled || !toolsState.toolCallEnabled }"
        >
          <div class="flex min-w-0 flex-1 flex-col gap-1.5">
            <div class="flex flex-wrap items-center gap-2">
              <span class="font-medium">{{ tool.displayName }}</span>
              <span class="badge badge-xs" :class="tool.isReadOnly ? 'badge-success badge-outline' : 'badge-warning'">
                {{ tool.isReadOnly ? '只读' : '有副作用' }}
              </span>
              <span v-if="!tool.pluginEnabled" class="badge badge-xs badge-warning badge-outline">所属插件已停用</span>
              <span v-if="!tool.hostEnabled" class="badge badge-xs badge-error badge-outline">宿主已停用</span>
            </div>
            <div class="flex flex-wrap items-center gap-x-2.5 gap-y-1 text-xs opacity-65">
              <span class="font-mono">{{ tool.name }}</span>
              <span v-if="tool.version" class="tabular-nums">v{{ tool.version }}</span>
              <span>· {{ tool.pluginName }}</span>
              <span v-if="tool.allowedSessions.length > 0">
                · 适用：{{ tool.allowedSessions.map(formatSessionScope).join(' / ') }}
              </span>
            </div>
            <p class="text-xs leading-relaxed opacity-75 [overflow-wrap:anywhere]">{{ tool.description }}</p>
          </div>
          <button
            class="btn btn-ghost btn-xs shrink-0 text-error"
            :disabled="toolsSaving"
            @click="setToolEnabled(tool, false)"
          >
            <PhTrash class="size-4" />移除
          </button>
        </div>
      </div>
      <div v-else-if="toolsState" class="rounded-box bg-base-200 px-4 py-3 text-sm opacity-70">
        当前未启用任何 Agent 工具，可点击右上角「添加工具」手动启用。
      </div>
    </section>

    <section v-if="sandbox" class="flex flex-col gap-3">
      <div class="flex flex-wrap items-center gap-2">
        <h3 class="font-semibold">沙箱与网络策略（nanocell）</h3>
        <span
          class="badge badge-xs"
          :class="sandbox.nativeLibraryFound ? 'badge-success badge-outline' : 'badge-warning'"
          :title="sandbox.nativeTarget ? `${sandbox.nativeTarget} (${sandbox.nativeBuildProfile ?? 'unknown'}${sandbox.nativeGitSha ? `, ${sandbox.nativeGitSha.slice(0, 7)}` : ''})` : undefined"
        >
          {{
            sandbox.nativeLibraryFound
              ? (sandbox.nativeVersion ? `原生库就绪 v${sandbox.nativeVersion}` : '原生库就绪')
              : '未发现 nanocell_ffi'
          }}
        </span>
        <span class="badge badge-xs" :class="sandbox.wasmAssetsFound ? 'badge-success badge-outline' : 'badge-ghost'">
          {{ sandbox.wasmAssetsFound ? 'L2 Bash 就绪' : '仅 L1 TS/Py' }}
        </span>
        <span class="badge badge-xs badge-ghost tabular-nums">活跃沙箱 {{ sandbox.activeSessions }}</span>
        <label class="ml-auto flex cursor-pointer items-center gap-2 text-sm">
          <span class="opacity-70">启用沙箱</span>
          <input v-model="sandbox.enabled" type="checkbox" class="toggle toggle-sm toggle-primary" />
        </label>
      </div>
      <p v-if="sandbox.lastError" class="text-xs text-error">{{ sandbox.lastError }}</p>
      <p class="text-sm opacity-70">
        沙箱工作区按对话会话惰性创建并随会话结束销毁；支持出站网络访问控制与私网隔离，保存后实时同步到活跃沙箱。
      </p>

      <div class="grid gap-3 md:grid-cols-4">
        <label class="flex flex-col gap-1 text-sm">
          <span class="text-xs opacity-70">最大并发沙箱数</span>
          <input v-model.number="sandbox.maxConcurrentSandboxes" type="number" min="1" max="32" class="input input-sm w-full tabular-nums" />
        </label>
        <label class="flex flex-col gap-1 text-sm">
          <span class="text-xs opacity-70">单沙箱内存上限（MiB）</span>
          <input v-model.number="sandbox.memoryLimitMb" type="number" min="32" max="2048" class="input input-sm w-full tabular-nums" />
        </label>
        <label class="flex flex-col gap-1 text-sm">
          <span class="text-xs opacity-70">VFS 容量上限（MiB）</span>
          <input v-model.number="sandbox.vfsQuotaMb" type="number" min="16" max="2048" class="input input-sm w-full tabular-nums" />
        </label>
        <label class="flex flex-col gap-1 text-sm">
          <span class="text-xs opacity-70">单次执行超时（秒）</span>
          <input v-model.number="sandbox.execTimeoutSeconds" type="number" min="5" max="600" class="input input-sm w-full tabular-nums" />
        </label>
      </div>

      <div class="flex flex-wrap gap-5 rounded-box bg-base-200 px-4 py-3 text-sm">
        <label class="flex cursor-pointer items-center gap-2">
          <input v-model="sandbox.allowNetwork" type="checkbox" class="checkbox checkbox-sm checkbox-primary" />
          <span>允许沙箱访问网络</span>
        </label>
        <label class="flex cursor-pointer items-center gap-2">
          <input v-model="sandbox.blockPrivateNetworks" type="checkbox" class="checkbox checkbox-sm checkbox-primary" />
          <span>默认拦截内网、回环与保留网段</span>
        </label>
        <label class="flex cursor-pointer items-center gap-2">
          <input v-model="sandbox.enableL3" type="checkbox" class="checkbox checkbox-sm" />
          <span>启用 L3 微虚拟机（预留）</span>
        </label>
      </div>

      <div class="grid gap-3 md:grid-cols-3">
        <label class="flex flex-col gap-1 text-sm">
          <span class="text-xs opacity-70">沙箱代理地址（可选）</span>
          <input v-model="sandbox.proxyUrl" class="input input-sm w-full font-mono" placeholder="例如 http://127.0.0.1:7890" />
        </label>
        <label class="flex flex-col gap-1 text-sm">
          <span class="text-xs opacity-70">nanocell_ffi 路径（可选覆盖）</span>
          <input v-model="sandbox.nativeLibraryPath" class="input input-sm w-full font-mono" placeholder="留空自动探测" />
        </label>
        <label class="flex flex-col gap-1 text-sm">
          <span class="text-xs opacity-70">L2 Wasm 目录（可选覆盖）</span>
          <input v-model="sandbox.wasmAssetsPath" class="input input-sm w-full font-mono" placeholder="留空自动探测" />
        </label>
      </div>

      <div class="grid gap-4 md:grid-cols-2">
        <div class="flex flex-col gap-2 rounded-box border border-base-300 bg-base-100 p-3">
          <div class="flex items-center justify-between">
            <span class="text-sm font-medium">禁止访问网段（Deny CIDR）</span>
            <span class="badge badge-xs badge-ghost tabular-nums">{{ sandbox.denyCidrs.length }}</span>
          </div>
          <div class="flex gap-2">
            <input
              v-model="denyCidrInput"
              class="input input-xs flex-1 font-mono"
              placeholder="例如 192.0.2.0/24"
              aria-label="添加禁止访问网段"
              @keyup.enter="addSandboxRule('denyCidrs')"
            />
            <button class="btn btn-xs" @click="addSandboxRule('denyCidrs')">
              <PhPlus class="size-3.5" />添加
            </button>
          </div>
          <ul v-if="sandbox.denyCidrs.length > 0" class="flex max-h-40 flex-col gap-1 overflow-y-auto">
            <li
              v-for="cidr in sandbox.denyCidrs"
              :key="cidr"
              class="flex items-center justify-between rounded-box bg-base-200 px-2.5 py-1 text-xs font-mono"
            >
              <span>{{ cidr }}</span>
              <button class="btn btn-ghost btn-xs btn-square text-error" aria-label="删除网段" @click="removeSandboxRule('denyCidrs', cidr)">
                <PhTrash class="size-3.5" />
              </button>
            </li>
          </ul>
          <p v-else class="text-xs opacity-60">暂无自定义禁止网段</p>
        </div>

        <div class="flex flex-col gap-2 rounded-box border border-base-300 bg-base-100 p-3">
          <div class="flex items-center justify-between">
            <span class="text-sm font-medium">显式放行网段（Allow CIDR）</span>
            <span class="badge badge-xs badge-ghost tabular-nums">{{ sandbox.allowCidrs.length }}</span>
          </div>
          <div class="flex gap-2">
            <input
              v-model="allowCidrInput"
              class="input input-xs flex-1 font-mono"
              placeholder="例如 198.51.100.0/24"
              aria-label="添加显式放行网段"
              @keyup.enter="addSandboxRule('allowCidrs')"
            />
            <button class="btn btn-xs" @click="addSandboxRule('allowCidrs')">
              <PhPlus class="size-3.5" />添加
            </button>
          </div>
          <ul v-if="sandbox.allowCidrs.length > 0" class="flex max-h-40 flex-col gap-1 overflow-y-auto">
            <li
              v-for="cidr in sandbox.allowCidrs"
              :key="cidr"
              class="flex items-center justify-between rounded-box bg-base-200 px-2.5 py-1 text-xs font-mono"
            >
              <span>{{ cidr }}</span>
              <button class="btn btn-ghost btn-xs btn-square text-error" aria-label="删除网段" @click="removeSandboxRule('allowCidrs', cidr)">
                <PhTrash class="size-3.5" />
              </button>
            </li>
          </ul>
          <p v-else class="text-xs opacity-60">暂无显式放行网段</p>
        </div>

        <div class="flex flex-col gap-2 rounded-box border border-base-300 bg-base-100 p-3">
          <div class="flex items-center justify-between">
            <span class="text-sm font-medium">禁止访问域名（Deny Domain）</span>
            <span class="badge badge-xs badge-ghost tabular-nums">{{ sandbox.denyDomains.length }}</span>
          </div>
          <div class="flex gap-2">
            <input
              v-model="denyDomainInput"
              class="input input-xs flex-1 font-mono"
              placeholder="例如 *.internal.example"
              aria-label="添加禁止访问域名"
              @keyup.enter="addSandboxRule('denyDomains')"
            />
            <button class="btn btn-xs" @click="addSandboxRule('denyDomains')">
              <PhPlus class="size-3.5" />添加
            </button>
          </div>
          <ul v-if="sandbox.denyDomains.length > 0" class="flex max-h-40 flex-col gap-1 overflow-y-auto">
            <li
              v-for="domain in sandbox.denyDomains"
              :key="domain"
              class="flex items-center justify-between rounded-box bg-base-200 px-2.5 py-1 text-xs font-mono"
            >
              <span>{{ domain }}</span>
              <button class="btn btn-ghost btn-xs btn-square text-error" aria-label="删除域名" @click="removeSandboxRule('denyDomains', domain)">
                <PhTrash class="size-3.5" />
              </button>
            </li>
          </ul>
          <p v-else class="text-xs opacity-60">暂无禁止访问域名</p>
        </div>

        <div class="flex flex-col gap-2 rounded-box border border-base-300 bg-base-100 p-3">
          <div class="flex items-center justify-between">
            <span class="text-sm font-medium">域名白名单（Allow Domain，留空不限）</span>
            <span class="badge badge-xs badge-ghost tabular-nums">{{ sandbox.allowDomains.length }}</span>
          </div>
          <div class="flex gap-2">
            <input
              v-model="allowDomainInput"
              class="input input-xs flex-1 font-mono"
              placeholder="例如 api.github.com"
              aria-label="添加域名白名单"
              @keyup.enter="addSandboxRule('allowDomains')"
            />
            <button class="btn btn-xs" @click="addSandboxRule('allowDomains')">
              <PhPlus class="size-3.5" />添加
            </button>
          </div>
          <ul v-if="sandbox.allowDomains.length > 0" class="flex max-h-40 flex-col gap-1 overflow-y-auto">
            <li
              v-for="domain in sandbox.allowDomains"
              :key="domain"
              class="flex items-center justify-between rounded-box bg-base-200 px-2.5 py-1 text-xs font-mono"
            >
              <span>{{ domain }}</span>
              <button class="btn btn-ghost btn-xs btn-square text-error" aria-label="删除域名" @click="removeSandboxRule('allowDomains', domain)">
                <PhTrash class="size-3.5" />
              </button>
            </li>
          </ul>
          <p v-else class="text-xs opacity-60">未启用域名白名单（允许所有未被拒绝的域名）</p>
        </div>
      </div>

      <div class="flex items-center gap-3">
        <button class="btn btn-primary btn-sm" :disabled="sandboxSaving" @click="saveSandboxSettings">
          <span v-if="sandboxSaving" class="loading loading-spinner loading-xs"></span>保存沙箱与网络策略
        </button>
      </div>
    </section>

    <section v-if="speech" class="flex flex-col gap-3">
      <div class="flex flex-wrap items-center gap-2">
        <h3 class="font-semibold">语音合成（GPT-SoVITS）</h3>
        <span
          v-if="speechTestResult"
          class="badge badge-xs"
          :class="speechTestResult.healthy ? 'badge-success badge-outline' : 'badge-error'"
        >
          {{ speechTestResult.message }}
        </span>
        <label class="ml-auto flex cursor-pointer items-center gap-2 text-sm">
          <span class="opacity-70">启用语音合成</span>
          <input v-model="speech.enabled" type="checkbox" class="toggle toggle-sm toggle-primary" />
        </label>
      </div>
      <p class="text-sm opacity-70">
        对接本地或自托管 GPT-SoVITS 服务（<span class="font-mono">/v1/audio/voices</span>、<span class="font-mono">/v1/audio/speech</span>）。音色库较大时可点击下方按钮在带搜索的分页对话框中选择默认音色。
      </p>

      <div class="flex flex-wrap items-end gap-2">
        <label class="flex min-w-64 flex-1 flex-col gap-1 text-sm">
          <span class="text-xs opacity-70">服务地址（Base URL）</span>
          <input v-model="speech.baseUrl" class="input input-sm w-full font-mono" placeholder="例如 http://127.0.0.1:9880" />
        </label>
        <button class="btn btn-sm" :disabled="speechTesting || !speech.baseUrl.trim()" @click="testSpeechConnection">
          <PhPlugsConnected class="size-4" />
          <span v-if="speechTesting" class="loading loading-spinner loading-xs"></span>
          测试连接
        </button>
      </div>

      <div class="flex flex-wrap items-center gap-3 rounded-box bg-base-200 px-4 py-3 text-sm">
        <span class="font-medium">默认音色</span>
        <span class="min-w-0 flex-1 truncate font-mono text-xs opacity-80">
          {{ speech.defaultVoice ? `${speech.defaultVoice}（集合：${speech.defaultModel || 'default'}）` : '未选择默认音色' }}
        </span>
        <button class="btn btn-sm" :disabled="!speech.baseUrl.trim()" @click="openVoicePickerModal">
          <PhMagnifyingGlass class="size-4" />选择音色
        </button>
      </div>

      <div class="grid gap-3 md:grid-cols-4">
        <label class="flex flex-col gap-1 text-sm">
          <span class="text-xs opacity-70">默认音色集合（model）</span>
          <input v-model="speech.defaultModel" class="input input-sm w-full font-mono" placeholder="default" />
        </label>
        <label class="flex flex-col gap-1 text-sm">
          <span class="text-xs opacity-70">音频格式</span>
          <select v-model="speech.responseFormat" class="select select-sm w-full font-mono">
            <option v-for="fmt in SPEECH_FORMATS" :key="fmt" :value="fmt">{{ fmt }}</option>
          </select>
        </label>
        <label class="flex flex-col gap-1 text-sm">
          <span class="text-xs opacity-70">语速倍率（0.5 - 2.0）</span>
          <input v-model.number="speech.speed" type="number" step="0.05" min="0.5" max="2.0" class="input input-sm w-full tabular-nums" />
        </label>
        <label class="flex flex-col gap-1 text-sm">
          <span class="text-xs opacity-70">单次最大字数 / 超时（秒）</span>
          <div class="flex gap-2">
            <input v-model.number="speech.maxCharacters" type="number" min="20" max="4000" class="input input-sm w-1/2 tabular-nums" aria-label="最大字数" />
            <input v-model.number="speech.timeoutSeconds" type="number" min="5" max="300" class="input input-sm w-1/2 tabular-nums" aria-label="超时秒数" />
          </div>
        </label>
      </div>

      <label class="flex cursor-pointer items-center gap-2 rounded-box bg-base-200 px-4 py-3 text-sm">
        <input v-model="speech.allowVoiceClone" type="checkbox" class="checkbox checkbox-sm checkbox-warning" />
        <span>允许参考音频即时音色克隆（<span class="font-mono text-xs">/api/gpt-sovits/clone/upload</span>，默认关闭，开启前请确认群内授权与合规要求）</span>
      </label>

      <div class="flex items-center gap-3">
        <button class="btn btn-primary btn-sm" :disabled="speechSaving" @click="saveSpeechSettings">
          <span v-if="speechSaving" class="loading loading-spinner loading-xs"></span>保存语音合成设置
        </button>
      </div>
    </section>

    <section v-if="outbound" class="flex flex-col gap-3">
      <h3 class="font-semibold">出站与多媒体配额</h3>
      <p class="text-sm opacity-70">
        限制模型单轮通过富媒体出站工具可发送的消息与文件数量，防刷屏与大文件滥用；纯短文本阈值设为 0 时保持全部用终末地长文卡片渲染。
      </p>
      <div class="grid gap-3 md:grid-cols-4">
        <label class="flex flex-col gap-1 text-sm">
          <span class="text-xs opacity-70">单轮最大消息条数</span>
          <input v-model.number="outbound.maxMessagesPerTurn" type="number" min="1" max="20" class="input input-sm w-full tabular-nums" />
        </label>
        <label class="flex flex-col gap-1 text-sm">
          <span class="text-xs opacity-70">单轮最大上传文件数</span>
          <input v-model.number="outbound.maxFilesPerTurn" type="number" min="1" max="10" class="input input-sm w-full tabular-nums" />
        </label>
        <label class="flex flex-col gap-1 text-sm">
          <span class="text-xs opacity-70">单文件体积上限（MiB）</span>
          <input v-model.number="outbound.maxFileSizeMb" type="number" min="1" max="200" class="input input-sm w-full tabular-nums" />
        </label>
        <label class="flex flex-col gap-1 text-sm">
          <span class="text-xs opacity-70">短纯文本直发阈值（0=卡片）</span>
          <input v-model.number="outbound.shortPlainTextThreshold" type="number" min="0" max="1000" class="input input-sm w-full tabular-nums" />
        </label>
      </div>
      <div class="flex items-center gap-3">
        <button class="btn btn-primary btn-sm" :disabled="outboundSaving" @click="saveOutboundSettings">
          <span v-if="outboundSaving" class="loading loading-spinner loading-xs"></span>保存出站配额
        </button>
      </div>
    </section>

    <Teleport to="body">
      <div v-if="scopeEditing" class="modal modal-open" role="dialog" aria-labelledby="gemini-scope-title">
        <div class="modal-box flex max-h-[80vh] w-11/12 max-w-md flex-col gap-3">
          <header class="flex items-center">
            <h3 id="gemini-scope-title" class="text-lg font-semibold">{{ SCOPE_LABEL[scopeEditing].title }}白名单</h3>
            <button class="btn btn-ghost btn-sm btn-square ml-auto" aria-label="关闭" @click="scopeEditing = null">
              <PhX class="size-4" />
            </button>
          </header>
          <div class="flex items-center gap-2">
            <span class="badge badge-sm badge-primary">仅白名单</span>
            <button class="btn btn-ghost btn-sm ml-auto" :disabled="scopeSelected.length === 0" @click="scopeSelected = []">
              清空选择
            </button>
          </div>
          <p class="text-xs opacity-70">
            只响应勾选的{{ SCOPE_LABEL[scopeEditing].title }}，不勾选则全部不响应。
          </p>
          <input v-model="scopeFilter" class="input input-sm w-full" placeholder="按名称或号码筛选" aria-label="筛选" />
          <ul class="min-h-0 flex-1 overflow-y-auto">
            <li v-for="candidate in filteredCandidates" :key="candidate.id">
              <label class="flex cursor-pointer items-center gap-3 rounded-box px-2 py-1.5 hover:bg-base-200">
                <input
                  type="checkbox"
                  class="checkbox checkbox-sm"
                  :checked="scopeSelected.includes(candidate.id)"
                  @change="toggleScopeSelected(candidate.id, ($event.target as HTMLInputElement).checked)"
                />
                <span class="[overflow-wrap:anywhere]">
                  {{ candidate.name ?? (scopeEditing === 'group' ? '（Bot 已不在该群）' : '（已不是好友）') }}
                  <span class="ml-1 text-xs opacity-60 tabular-nums">{{ candidate.id }}</span>
                </span>
              </label>
            </li>
            <li v-if="scopeLoading" class="py-4 text-center">
              <span class="loading loading-spinner loading-sm"></span>
            </li>
            <li v-else-if="filteredCandidates.length === 0" class="py-4 text-center text-sm opacity-60">
              {{ scopeCandidates.length === 0 ? `没有${SCOPE_LABEL[scopeEditing].noun}（Bot 未连接）` : '没有匹配的项' }}
            </li>
          </ul>
          <footer class="flex items-center gap-2">
            <span class="text-sm opacity-70 tabular-nums">已选 {{ scopeSelected.length }} 个{{ SCOPE_LABEL[scopeEditing].noun }}</span>
            <button class="btn btn-ghost btn-sm ml-auto" @click="scopeEditing = null">取消</button>
            <button class="btn btn-primary btn-sm" :disabled="scopeLoading" @click="saveScope">保存</button>
          </footer>
        </div>
      </div>
    </Teleport>

    <Teleport to="body">
      <div
        v-if="usage && usageDetailModal"
        class="modal modal-open"
        role="dialog"
        aria-labelledby="gemini-usage-modal-title"
        @click.self="usageDetailModal = null"
      >
        <div class="modal-box flex max-h-[80vh] w-11/12 max-w-4xl flex-col gap-3">
          <header class="flex flex-wrap items-center gap-2">
            <h3 id="gemini-usage-modal-title" class="text-lg font-semibold">
              {{ usageDetailModal === 'model' ? '按模型用量明细' : '按日用量明细' }}
            </h3>
            <span class="badge badge-sm badge-ghost">{{ usageRangeLabel }}</span>
            <div class="join ml-auto" role="group" aria-label="切换明细维度">
              <button
                class="btn join-item btn-xs"
                :class="{ 'btn-active': usageDetailModal === 'model' }"
                :disabled="usage.byModel.length === 0"
                @click="usageDetailModal = 'model'"
              >
                按模型（{{ usage.byModel.length }}）
              </button>
              <button
                class="btn join-item btn-xs"
                :class="{ 'btn-active': usageDetailModal === 'daily' }"
                :disabled="usage.daily.length === 0"
                @click="usageDetailModal = 'daily'"
              >
                按日（{{ usage.daily.length }}）
              </button>
            </div>
            <button class="btn btn-ghost btn-sm btn-square" aria-label="关闭" @click="usageDetailModal = null">
              <PhX class="size-4" />
            </button>
          </header>

          <div class="min-h-0 flex-1 overflow-auto">
            <table v-if="usageDetailModal === 'model'" class="table table-sm table-pin-rows">
              <thead>
                <tr>
                  <th>模型</th>
                  <th class="text-right">请求数</th>
                  <th class="text-right">输入（缓存）</th>
                  <th class="text-right">输出（思考）</th>
                  <th class="text-right">总计 Token</th>
                  <th class="text-right">缓存命中率</th>
                  <th class="text-right">成本 (USD)</th>
                </tr>
              </thead>
              <tbody class="tabular-nums">
                <tr v-for="row in usage.byModel" :key="row.model">
                  <td class="font-mono">{{ row.model }}</td>
                  <td class="text-right">{{ formatNumber(row.metrics.requestCount) }}</td>
                  <td class="text-right">{{ formatNumber(row.metrics.promptTokens) }}（{{ formatNumber(row.metrics.cachedTokens) }}）</td>
                  <td class="text-right">{{ formatNumber(row.metrics.candidatesTokens) }}（{{ formatNumber(row.metrics.thoughtsTokens) }}）</td>
                  <td class="text-right">{{ formatNumber(row.metrics.totalTokens) }}</td>
                  <td class="text-right">{{ formatRate(row.metrics.cacheHitRate, row.metrics.promptTokens) }}</td>
                  <td class="text-right font-mono">{{ formatUsd(row.metrics.costUsd) }}</td>
                </tr>
              </tbody>
            </table>

            <table v-else class="table table-sm table-pin-rows">
              <thead>
                <tr>
                  <th>日期</th>
                  <th class="text-right">请求数</th>
                  <th class="text-right">输入（缓存）</th>
                  <th class="text-right">输出（思考）</th>
                  <th class="text-right">总计 Token</th>
                  <th class="text-right">缓存命中率</th>
                  <th class="text-right">成本 (USD)</th>
                </tr>
              </thead>
              <tbody class="tabular-nums">
                <tr v-for="row in usage.daily" :key="row.date">
                  <td class="font-mono">{{ row.date }}</td>
                  <td class="text-right">{{ formatNumber(row.metrics.requestCount) }}</td>
                  <td class="text-right">{{ formatNumber(row.metrics.promptTokens) }}（{{ formatNumber(row.metrics.cachedTokens) }}）</td>
                  <td class="text-right">{{ formatNumber(row.metrics.candidatesTokens) }}（{{ formatNumber(row.metrics.thoughtsTokens) }}）</td>
                  <td class="text-right">{{ formatNumber(row.metrics.totalTokens) }}</td>
                  <td class="text-right">{{ formatRate(row.metrics.cacheHitRate, row.metrics.promptTokens) }}</td>
                  <td class="text-right font-mono">{{ formatUsd(row.metrics.costUsd) }}</td>
                </tr>
              </tbody>
            </table>
          </div>

          <footer class="flex items-center justify-end gap-2">
            <button class="btn btn-sm" @click="usageDetailModal = null">关闭</button>
          </footer>
        </div>
      </div>
    </Teleport>

    <Teleport to="body">
      <div
        v-if="toolModalOpen"
        class="modal modal-open"
        role="dialog"
        aria-labelledby="gemini-tool-modal-title"
        @click.self="toolModalOpen = false"
      >
        <div class="modal-box flex max-h-[82vh] w-11/12 max-w-3xl flex-col gap-4">
          <header class="flex shrink-0 items-center gap-2">
            <h3 id="gemini-tool-modal-title" class="text-lg font-semibold">添加 Agent 工具</h3>
            <span v-if="toolsState" class="badge badge-sm badge-ghost tabular-nums">
              可添加 {{ filteredAvailableTools.length }} 项
            </span>
            <button class="btn btn-ghost btn-sm btn-square ml-auto" aria-label="关闭" @click="toolModalOpen = false">
              <PhX class="size-4" />
            </button>
          </header>
          <p class="shrink-0 text-xs leading-relaxed opacity-70">
            展示当前尚未在 Gemini 中启用的已登记工具；标记「有副作用」的工具可能主动发消息或修改数据，请确认后再添加。
          </p>
          <input
            v-model="toolFilter"
            class="input input-sm w-full shrink-0"
            placeholder="按工具名、说明或所属插件筛选"
            aria-label="筛选工具"
          />
          <div class="min-h-0 flex-1 overflow-y-auto pr-1">
            <div v-if="toolsLoading" class="py-6 text-center">
              <span class="loading loading-spinner loading-sm"></span>
            </div>
            <div v-else-if="filteredAvailableTools.length === 0" class="py-6 text-center text-sm opacity-60">
              {{ (toolsState?.availableToAdd.length ?? 0) === 0 ? '没有更多可添加的工具' : '没有匹配的工具' }}
            </div>
            <div v-else class="flex flex-col gap-3">
              <div
                v-for="tool in filteredAvailableTools"
                :key="tool.name"
                class="flex items-start justify-between gap-5 rounded-box border border-base-300 bg-base-200 px-4 py-3.5 text-sm"
                :class="{ 'opacity-65': !tool.pluginEnabled || !tool.hostEnabled }"
              >
                <div class="flex min-w-0 flex-1 flex-col gap-1.5">
                  <div class="flex flex-wrap items-center gap-2">
                    <span class="font-medium">{{ tool.displayName }}</span>
                    <span class="badge badge-xs shrink-0" :class="tool.isReadOnly ? 'badge-success badge-outline' : 'badge-warning'">
                      {{ tool.isReadOnly ? '只读' : '有副作用' }}
                    </span>
                    <span v-if="!tool.pluginEnabled" class="badge badge-xs badge-warning badge-outline shrink-0">所属插件已停用</span>
                    <span v-if="!tool.hostEnabled" class="badge badge-xs badge-error badge-outline shrink-0">宿主已停用</span>
                  </div>
                  <div class="flex flex-wrap items-center gap-x-3 gap-y-1 text-xs opacity-65">
                    <span class="font-mono">{{ tool.name }}</span>
                    <span v-if="tool.version" class="tabular-nums">v{{ tool.version }}</span>
                    <span>· {{ tool.pluginName }}</span>
                    <span v-if="tool.allowedSessions.length > 0">
                      · 适用：{{ tool.allowedSessions.map(formatSessionScope).join(' / ') }}
                    </span>
                  </div>
                  <p class="text-xs leading-relaxed opacity-80 [overflow-wrap:anywhere]">{{ tool.description }}</p>
                </div>
                <button
                  class="btn btn-primary btn-sm shrink-0"
                  :disabled="toolsSaving"
                  @click="setToolEnabled(tool, true)"
                >
                  <PhPlus class="size-4" />添加
                </button>
              </div>
            </div>
          </div>
          <footer class="flex shrink-0 items-center justify-end gap-2">
            <button class="btn btn-sm" @click="toolModalOpen = false">关闭</button>
          </footer>
        </div>
      </div>
    </Teleport>

    <Teleport to="body">
      <div
        v-if="promptModalOpen"
        class="modal modal-open"
        role="dialog"
        aria-labelledby="gemini-prompt-modal-title"
        @click.self="promptModalOpen = false"
      >
        <div class="modal-box flex max-h-[85vh] w-11/12 max-w-2xl flex-col gap-3">
          <header class="flex items-center gap-2">
            <h3 id="gemini-prompt-modal-title" class="text-lg font-semibold">编辑系统提示词</h3>
            <button class="btn btn-ghost btn-sm btn-square ml-auto" aria-label="关闭" @click="promptModalOpen = false">
              <PhX class="size-4" />
            </button>
          </header>
          <p class="text-xs opacity-70">每次对话请求都会附带此 System Instruction（支持多行文本）；留空保存则不发送。</p>
          <textarea
            v-model="promptDraft"
            class="textarea w-full min-h-64 flex-1 font-mono text-sm leading-6"
            rows="12"
            :maxlength="SYSTEM_PROMPT_MAX_LENGTH"
            placeholder="例如：你是一个严谨的技术助手，请始终使用简体中文回答……"
            aria-label="系统提示词"
          />
          <footer class="flex items-center gap-2">
            <span class="text-xs opacity-60 tabular-nums">{{ promptDraft.trim().length }} / {{ SYSTEM_PROMPT_MAX_LENGTH }} 字</span>
            <button class="btn btn-ghost btn-sm ml-auto" :disabled="promptSaving || promptDraft.length === 0" @click="promptDraft = ''">
              清空
            </button>
            <button class="btn btn-ghost btn-sm" :disabled="promptSaving" @click="promptModalOpen = false">取消</button>
            <button class="btn btn-primary btn-sm" :disabled="promptSaving" @click="saveSystemPrompt">
              <span v-if="promptSaving" class="loading loading-spinner loading-xs"></span>保存
            </button>
          </footer>
        </div>
      </div>
    </Teleport>

    <Teleport to="body">
      <div
        v-if="voiceModalOpen && speech"
        class="modal modal-open"
        role="dialog"
        aria-labelledby="gemini-voice-modal-title"
        @click.self="voiceModalOpen = false"
      >
        <div class="modal-box flex max-h-[82vh] w-11/12 max-w-3xl flex-col gap-3">
          <header class="flex shrink-0 items-center gap-2">
            <h3 id="gemini-voice-modal-title" class="text-lg font-semibold">选择 GPT-SoVITS 音色</h3>
            <span v-if="voicePage" class="badge badge-sm badge-ghost tabular-nums">共 {{ voicePage.total }} 个匹配</span>
            <button
              class="btn btn-ghost btn-xs btn-square ml-auto"
              aria-label="强制刷新音色目录"
              :disabled="voiceLoading"
              @click="loadSpeechVoices(true)"
            >
              <PhArrowsClockwise class="size-4" :class="{ 'animate-spin': voiceLoading }" />
            </button>
            <button class="btn btn-ghost btn-sm btn-square" aria-label="关闭" @click="voiceModalOpen = false">
              <PhX class="size-4" />
            </button>
          </header>

          <div class="flex shrink-0 flex-wrap gap-2">
            <input
              v-model="voiceQuery"
              class="input input-sm min-w-48 flex-1"
              placeholder="输入音色名称、ID 或描述关键字搜索…"
              aria-label="搜索音色"
              @input="scheduleVoiceSearch"
              @keyup.enter="loadSpeechVoices(false)"
            />
            <select
              v-if="voicePage && voicePage.models.length > 1"
              v-model="voiceModelFilter"
              class="select select-sm font-mono"
              aria-label="按音色集合筛选"
              @change="voiceOffset = 0; loadSpeechVoices(false)"
            >
              <option value="">全部集合</option>
              <option v-for="m in voicePage.models" :key="m" :value="m">{{ m }}</option>
            </select>
          </div>

          <div v-if="voiceError" role="alert" class="alert alert-error shrink-0 py-2 text-xs">{{ voiceError }}</div>

          <div class="min-h-0 flex-1 overflow-y-auto pr-1">
            <div v-if="voiceLoading" class="py-8 text-center">
              <span class="loading loading-spinner loading-sm"></span>
            </div>
            <div v-else-if="!voicePage || voicePage.items.length === 0" class="py-8 text-center text-sm opacity-60">
              未找到匹配的音色
            </div>
            <ul v-else class="flex flex-col gap-1.5">
              <li v-for="item in voicePage.items" :key="`${item.model}:${item.id}`">
                <button
                  type="button"
                  class="flex w-full items-start gap-3 rounded-box border px-3 py-2 text-left text-sm transition-colors hover:bg-base-200"
                  :class="speech.defaultVoice === item.id ? 'border-primary bg-base-200' : 'border-base-300 bg-base-100'"
                  @click="selectVoiceItem(item)"
                >
                  <div class="flex min-w-0 flex-1 flex-col gap-0.5">
                    <div class="flex flex-wrap items-center gap-2">
                      <span class="font-medium">{{ item.name }}</span>
                      <span class="font-mono text-xs opacity-60">{{ item.id }}</span>
                      <span class="badge badge-xs badge-ghost font-mono">{{ item.model }}</span>
                      <span v-if="item.taskMode" class="badge badge-xs badge-outline">{{ item.taskMode }}</span>
                    </div>
                    <p v-if="item.description" class="text-xs opacity-70 [overflow-wrap:anywhere]">{{ item.description }}</p>
                  </div>
                  <span v-if="speech.defaultVoice === item.id" class="badge badge-xs badge-primary">当前</span>
                </button>
              </li>
            </ul>
          </div>

          <footer class="flex flex-wrap items-center gap-2">
            <div v-if="voicePage && voicePage.total > VOICE_PAGE_SIZE" class="join">
              <button class="btn join-item btn-xs" :disabled="voiceLoading || voiceCurrentPage <= 1" @click="goToVoicePage(-1)">
                上一页
              </button>
              <span class="btn join-item btn-xs btn-disabled tabular-nums">{{ voiceCurrentPage }} / {{ voiceTotalPages }}</span>
              <button class="btn join-item btn-xs" :disabled="voiceLoading || voiceCurrentPage >= voiceTotalPages" @click="goToVoicePage(1)">
                下一页
              </button>
            </div>
            <button
              class="btn btn-ghost btn-sm ml-auto"
              :disabled="!speech.defaultVoice"
              @click="speech.defaultVoice = ''; voiceModalOpen = false"
            >
              清空选择
            </button>
            <button class="btn btn-sm" @click="voiceModalOpen = false">关闭</button>
          </footer>
        </div>
      </div>
    </Teleport>
  </div>
</template>
