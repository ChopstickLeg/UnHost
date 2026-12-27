import { describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import ServiceTasks from '../ServiceTasks.vue'
import type { ServiceTask } from '@/lib/applications'

const sampleTasks: ServiceTask[] = [
  {
    taskId: 'abcdef1234567890',
    slot: 1,
    nodeId: 'node-1',
    nodeHostname: 'worker-01',
    desiredState: 'running',
    state: 'running',
    message: 'started',
    error: null,
    image: 'nginx:stable',
    createdAt: '2026-12-27T01:00:00Z',
    updatedAt: '2026-12-27T01:01:00Z',
  },
  {
    taskId: 'fedcba0987654321',
    slot: null,
    nodeId: null,
    nodeHostname: null,
    desiredState: 'running',
    state: 'pending',
    message: 'no suitable node',
    error: 'constraint mismatch',
    image: 'nginx:stable',
    createdAt: '2026-12-27T01:02:00Z',
    updatedAt: null,
  },
]

describe('ServiceTasks', () => {
  it('renders tasks with slot column for replicated mode and unassigned fallback', () => {
    const wrapper = mount(ServiceTasks, {
      props: { tasks: sampleTasks, serviceMode: 'replicated' },
    })
    expect(wrapper.text()).toContain('1 running · 2 tasks')
    expect(wrapper.findAll('thead th').map(th => th.text())).toContain('Slot')
    expect(wrapper.text()).toContain('abcdef123456')
    expect(wrapper.text()).toContain('worker-01')
    expect(wrapper.text()).toContain('Unassigned')
    expect(wrapper.text()).toContain('constraint mismatch')
    expect(wrapper.text()).toContain('(desired: running)')
  })

  it('omits slot column for global and global-job modes', () => {
    const globalWrapper = mount(ServiceTasks, {
      props: { tasks: sampleTasks, serviceMode: 'global' },
    })
    expect(globalWrapper.findAll('thead th').map(th => th.text())).not.toContain('Slot')

    const globalJobWrapper = mount(ServiceTasks, {
      props: { tasks: sampleTasks, serviceMode: 'global-job' },
    })
    expect(globalJobWrapper.findAll('thead th').map(th => th.text())).not.toContain('Slot')
  })

  it('shows empty state when Docker reports no tasks', () => {
    const wrapper = mount(ServiceTasks, {
      props: { tasks: [], serviceMode: 'replicated' },
    })
    expect(wrapper.text()).toContain('No tasks reported by Docker Swarm.')
    expect(wrapper.find('table').exists()).toBe(false)
  })
})
