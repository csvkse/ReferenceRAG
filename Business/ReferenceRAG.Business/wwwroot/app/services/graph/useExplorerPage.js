import { ref } from 'vue';

export function useExplorerPage(fetchPage) {
    const items = ref([]);
    const error = ref('');
    const loading = ref(false);
    const hasNext = ref(false);
    const hasPrevious = ref(false);
    let pending = null;
    let criteria = {};
    let cursors = [undefined];
    let nextCursor;

    const cancel = () => {
        pending?.abort();
        pending = null;
        loading.value = false;
    };

    const reset = () => {
        cancel();
        items.value = [];
        error.value = '';
        hasNext.value = false;
        hasPrevious.value = false;
        cursors = [undefined];
        nextCursor = undefined;
    };

    const read = async (positions) => {
        cancel();
        const request = new AbortController();
        pending = request;
        loading.value = true;
        error.value = '';
        try {
            const cursor = positions.at(-1);
            const { data } = await fetchPage(cursor ? { ...criteria, cursor } : criteria, request.signal);
            if (pending !== request) return;
            items.value = data.items;
            nextCursor = data.nextCursor;
            cursors = positions;
            hasNext.value = Boolean(nextCursor);
            hasPrevious.value = cursors.length > 1;
        } catch (failure) {
            if (pending === request)
                error.value = failure.response?.data?.error || '加载失败，请重试。';
        } finally {
            if (pending === request) {
                loading.value = false;
                pending = null;
            }
        }
    };

    const load = (params) => {
        reset();
        criteria = { ...params };
        return read(cursors);
    };

    return {
        items, error, loading, hasNext, hasPrevious, load, reset, cancel,
        refresh: () => read(cursors),
        next: () => nextCursor && read([...cursors, nextCursor]),
        previous: () => cursors.length > 1 && read(cursors.slice(0, -1))
    };
}
