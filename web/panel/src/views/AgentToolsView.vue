<script setup lang="ts">
import { PhArrowClockwise } from '@phosphor-icons/vue'
import { computed, onMounted, ref } from 'vue'
import { api, describeError, request } from '../api'
import PageToolbar from '../components/PageToolbar.vue'
import type { AgentSessionScope, AgentToolSnapshot } from '../types'

const SESSION_LABELS: Record<AgentSessionScope, string> = {
  groupShared: '群共享',
  groupPersonal: '群个人',
  private: '私聊'
}

const tools = ref<AgentToolSnapshot[]>([])
const filter = ref('')
const loading = ref(false)
const toggling = ref<string | null>(null)
const error = ref('')

const filteredTools = computed(() => {
  const keyword = filter.value.trim().toLowerCase()
  if (!keyword) return tools.value
  return tools.value.filter((tool) => {
    if (tool.name.toLowerCase().includes(keyword)) return true
    if (tool.displayName.toLowerCase().includes(keyword)) return true
    if (tool.description.toLowerCase().includes(keyword)) return true
    if (tool.pluginName.toLowerCase().includes(keyword) || tool.pluginId.toLowerCase().includes(keyword)) return true
    return tool.consumers.some(
      (consumer) => consumer.pluginName.toLowerCase().includes(keyword) || consumer.pluginId.toLowerCase().includes(keyword)
    )
  })
})

const effectiveCount = computed(() => tools.value.filter((tool) => tool.effectiveEnabled).length)

onMounted(() => void refresh())

async function refresh(): Promise<void> {
  loading.value = true
  error.value = ''
  try {
    tools.value = await request<AgentToolSnapshot[]>('/api/agent-tools')
  } catch (e) {
    error.value = describeError(e)
  } finally {
    loading.value = false
  }
}

async function toggle(tool: AgentToolSnapshot): Promise<void> {
  toggling.value = tool.name
  error.value = ''
  try {
    const action = tool.hostEnabled ? 'disable' : 'enable'
    await api.post(`/api/agent-tools/${encodeURIComponent(tool.name)}/${action}`)
    await refresh()
  } catch (e) {
    error.value = describeError(e)
  } finally {
    toggling.value = null
  }
}
</script>

<template>
  <PageToolbar>
    <input
      v-model="filter"
      type="search"
      class="input input-sm surface w-64"
      placeholder="筛选工具、提供方或使用插件"
      aria-label="筛选 Agent 工具"
    />
    <button class="btn btn-sm surface" :disabled="loading || toggling !== null" @click="refresh">
      <PhArrowClockwise class="size-4" :class="{ 'animate-spin': loading }" aria-hidden="true" />刷新
    </button>
    <span class="ml-auto text-sm opacity-70 tabular-nums">
      已注册 {{ tools.length }} 个 · 生效 {{ effectiveCount }} 个
    </span>
  </PageToolbar>

  <div v-if="error" role="alert" class="alert alert-error">{{ error }}</div>

  <section class="surface card flex-1">
    <div class="card-body">
      <p class="text-sm opacity-70">
        管理各插件向宿主注册的 Agent 工具：只读工具首次发现默认启用，有副作用工具默认停用；宿主停用后对所有消费插件立即生效。
      </p>
      <table class="table">
        <thead>
          <tr>
            <th>工具</th>
            <th class="w-28">提供插件</th>
            <th class="w-20">版本</th>
            <th class="w-32">使用插件</th>
            <th class="w-16">启用</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="tool in filteredTools" :key="tool.name" :class="{ 'opacity-65': !tool.effectiveEnabled }">
            <td>
              <div class="flex flex-wrap items-center gap-2">
                <span class="font-semibold">{{ tool.displayName }}</span>
                <span class="font-mono text-xs opacity-60">{{ tool.name }}</span>
                <span class="badge badge-xs" :class="tool.isReadOnly ? 'badge-success badge-outline' : 'badge-warning'">
                  {{ tool.isReadOnly ? '只读' : '有副作用' }}
                </span>
                <span v-for="scope in tool.allowedSessions" :key="scope" class="badge badge-xs badge-ghost">
                  {{ SESSION_LABELS[scope] }}
                </span>
              </div>
              <div class="mt-0.5 text-sm opacity-70 [overflow-wrap:anywhere]">{{ tool.description }}</div>
              <div v-if="!tool.pluginEnabled" class="mt-0.5 text-xs text-warning">提供插件已停用，当前不可被调用</div>
              <div v-else-if="!tool.hostEnabled" class="mt-0.5 text-xs opacity-60">已在宿主层全局停用</div>
            </td>
            <td>
              <div class="flex flex-wrap items-center gap-1.5">
                <RouterLink :to="`/plugins/${tool.pluginId}`" class="link font-medium">{{ tool.pluginName }}</RouterLink>
                <span v-if="!tool.pluginEnabled" class="badge badge-warning badge-outline badge-xs">已停用</span>
              </div>
              <div class="text-xs opacity-60">{{ tool.pluginId }}</div>
            </td>
            <td class="tabular-nums">{{ tool.version || '—' }}</td>
            <td>
              <div v-if="tool.consumers.length > 0" class="flex flex-wrap gap-1.5">
                <RouterLink
                  v-for="consumer in tool.consumers"
                  :key="consumer.pluginId"
                  :to="`/plugins/${consumer.pluginId}`"
                  class="badge badge-sm gap-1"
                  :class="consumer.pluginEnabled ? 'badge-primary badge-outline' : 'badge-ghost opacity-70'"
                >
                  {{ consumer.pluginName }}
                  <span v-if="!consumer.pluginEnabled">（已停用）</span>
                </RouterLink>
              </div>
              <span v-else class="text-sm opacity-50">暂无</span>
            </td>
            <td>
              <input
                type="checkbox"
                class="toggle toggle-success"
                :aria-label="`切换工具 ${tool.displayName}`"
                :checked="tool.hostEnabled"
                :disabled="loading || toggling !== null"
                @change="toggle(tool)"
              />
            </td>
          </tr>
          <tr v-if="!loading && filteredTools.length === 0">
            <td colspan="5" class="text-center opacity-60">
              {{ tools.length === 0 ? '暂无已注册的 Agent 工具（提供工具的插件启用并初始化后会显示在此）' : '没有匹配的 Agent 工具' }}
            </td>
          </tr>
        </tbody>
      </table>
    </div>
  </section>
</template>
