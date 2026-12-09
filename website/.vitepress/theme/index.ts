import { h } from 'vue'
import DefaultTheme from 'vitepress/theme'
import type { Theme } from 'vitepress'
import './custom.css'
import CopyPackageCommand from './components/CopyPackageCommand.vue'
import HomeHeroDemo from './components/HomeHeroDemo.vue'
import HomeQuickStart from './components/HomeQuickStart.vue'
import InspectorDownloadButton from './components/InspectorDownloadButton.vue'

export default {
  extends: DefaultTheme,
  enhanceApp({ app }) {
    app.component('HomeQuickStart', HomeQuickStart)
  },
  Layout() {
    return h(DefaultTheme.Layout, null, {
      'home-hero-actions-after': () =>
        h('div', { class: 'home-hero-downloads' }, [
          h(InspectorDownloadButton),
          h(CopyPackageCommand),
        ]),
      'home-hero-after': () => h(HomeHeroDemo),
    })
  },
} satisfies Theme
