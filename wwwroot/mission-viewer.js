export async function openMedia(reference, type) {
    const stream = await reference.stream();
    const blob = await new Response(stream, { headers: { "Content-Type": type } }).blob();
    return URL.createObjectURL(blob);
}

export function release(url) {
    URL.revokeObjectURL(url);
}
