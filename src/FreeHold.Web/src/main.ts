import { mount } from 'svelte';
import App from './screens/App.svelte';
import './screens/app.css';
import { setUp } from './setup.ts';

mount(App, { target: document.getElementById('app')!, props: { app: await setUp() } });
