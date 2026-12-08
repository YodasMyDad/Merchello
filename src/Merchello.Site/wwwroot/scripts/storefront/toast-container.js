export function registerToastContainer(Alpine) {
    Alpine.data("toastContainer", () => ({
        toasts: [],
        nextId: 0,

        init() {
            window.addEventListener("show-toast", (event) => {
                const { message, type, duration, action } = event.detail || {};
                if (!message) return;
                this.addToast(message, type, duration, action);
            });

            window.addEventListener("keydown", (event) => {
                if (event.key === "Escape" && this.toasts.length > 0) {
                    const last = this.toasts[this.toasts.length - 1];
                    this.removeToast(last.id);
                }
            });
        },

        addToast(message, type = "success", duration = 4000, action = null) {
            const id = this.nextId++;
            const normalizedType = ["success", "danger", "warning", "info"].includes(type) ? type : "success";
            this.toasts.push({
                id,
                message,
                type: normalizedType,
                action: action && action.label && action.href ? action : null
            });

            if (duration > 0) {
                setTimeout(() => this.removeToast(id), duration);
            }
        },

        removeToast(id) {
            this.toasts = this.toasts.filter((toast) => toast.id !== id);
        }
    }));
}
