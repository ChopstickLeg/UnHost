<script setup lang="ts">
import type { HTMLAttributes } from 'vue'
import { computed } from 'vue'
import {
  SelectContent,
  SelectItem,
  SelectItemIndicator,
  SelectItemText,
  SelectPortal,
  SelectRoot,
  SelectTrigger,
  SelectValue,
  SelectViewport,
} from 'reka-ui'
import { Check, ChevronDown } from '@lucide/vue'
import { cn } from 'cn'

defineOptions({ name: 'UiSelect' })

export interface SelectOption {
  value: string
  label: string
  description?: string
  disabled?: boolean
}

const EMPTY_SENTINEL = '__unhost_select_empty__'

const props = withDefaults(defineProps<{
  id?: string
  modelValue?: string
  options: SelectOption[]
  placeholder?: string
  disabled?: boolean
  class?: HTMLAttributes['class']
  contentClass?: HTMLAttributes['class']
  ariaLabel?: string
}>(), {
  modelValue: '',
  placeholder: 'Select an option…',
  disabled: false,
})

const emit = defineEmits<{
  (e: 'update:modelValue', value: string): void
  (e: 'change', value: string): void
}>()

const hasEmptyOption = computed(() => props.options.some(option => option.value === ''))

const mappedOptions = computed(() =>
  props.options.map(option => ({
    ...option,
    internalValue: option.value === '' ? EMPTY_SENTINEL : option.value,
  })),
)

const internalValue = computed<string | undefined>({
  get() {
    if (props.modelValue === '') {
      return hasEmptyOption.value ? EMPTY_SENTINEL : undefined
    }
    return props.modelValue
  },
  set(next) {
    const resolved = next === undefined || next === EMPTY_SENTINEL ? '' : String(next)
    if (resolved !== props.modelValue) {
      emit('update:modelValue', resolved)
    }
    emit('change', resolved)
  },
})

const selectedOption = computed(() =>
  props.options.find(option => option.value === props.modelValue) ?? null,
)
</script>

<template>
  <SelectRoot v-model="internalValue" :disabled="disabled">
    <SelectTrigger
      :id="id"
      :aria-label="ariaLabel"
      data-slot="select-trigger"
      :class="cn(
        'dark:bg-input/30 border-input focus-visible:border-ring focus-visible:ring-ring/50 hover:bg-accent/60 hover:border-foreground/25 data-[state=open]:border-ring data-[state=open]:ring-ring/50 data-[state=open]:ring-3 flex h-9 w-full items-center justify-between gap-2 rounded-lg border bg-background px-3 py-1.5 text-sm text-foreground shadow-xs outline-none transition-colors disabled:cursor-not-allowed disabled:opacity-50',
        props.class,
      )"
    >
      <SelectValue :placeholder="placeholder" class="truncate text-left">
        <span v-if="selectedOption" class="truncate">{{ selectedOption.label }}</span>
        <span v-else class="truncate text-muted-foreground">{{ placeholder }}</span>
      </SelectValue>
      <ChevronDown class="size-4 shrink-0 text-muted-foreground transition-transform duration-150" aria-hidden="true" />
    </SelectTrigger>

    <SelectPortal>
      <SelectContent
        position="popper"
        :side-offset="4"
        :class="cn(
          'z-50 max-h-72 min-w-[var(--reka-select-trigger-width)] overflow-hidden rounded-lg border border-border bg-popover text-popover-foreground shadow-xl',
          props.contentClass,
        )"
      >
        <SelectViewport class="max-h-72 overflow-y-auto p-1">
          <SelectItem
            v-for="option in mappedOptions"
            :key="option.internalValue"
            :value="option.internalValue"
            :disabled="option.disabled"
            class="relative flex w-full cursor-pointer select-none items-center justify-between gap-3 rounded-md py-1.5 pl-8 pr-3 text-sm text-popover-foreground outline-none transition-colors hover:bg-accent hover:text-accent-foreground data-[highlighted]:bg-accent data-[highlighted]:text-accent-foreground data-[state=checked]:bg-accent/50 data-[state=checked]:font-medium data-[disabled]:pointer-events-none data-[disabled]:opacity-50"
          >
            <span class="absolute left-2.5 flex size-4 items-center justify-center">
              <SelectItemIndicator>
                <Check class="size-3.5 text-emerald-400" aria-hidden="true" />
              </SelectItemIndicator>
            </span>
            <SelectItemText class="truncate">{{ option.label }}</SelectItemText>
            <span v-if="option.description" class="shrink-0 font-mono text-[11px] text-muted-foreground">
              {{ option.description }}
            </span>
          </SelectItem>
        </SelectViewport>
      </SelectContent>
    </SelectPortal>
  </SelectRoot>
</template>
