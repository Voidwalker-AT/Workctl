-- WorkCtl Neovim Keymaps & Built-In Help
-- Preserves native Neovim bindings (Ctrl+C, Ctrl+A, Tab, Esc, Visual/Insert modes).

local map = vim.keymap.set

-- Clear search highlight cleanly with <leader>h
map("n", "<leader>h", "<cmd>nohlsearch<CR>", { desc = "Clear search highlight" })

-- Quick save & quit helpers (respecting unsaved buffer safeguards)
map("n", "<leader>w", "<cmd>write<CR>", { desc = "Save current file" })
map("n", "<leader>q", "<cmd>confirm quit<CR>", { desc = "Quit (confirm if unsaved)" })

-- Buffer navigation
map("n", "<leader>bn", "<cmd>bnext<CR>", { desc = "Next buffer" })
map("n", "<leader>bp", "<cmd>bprevious<CR>", { desc = "Previous buffer" })
map("n", "<leader>bd", "<cmd>confirm bdelete<CR>", { desc = "Close buffer (confirm if unsaved)" })

-- Built-in WorkCtl editor help command
vim.api.nvim_create_user_command("WorkCtlHelp", function()
  local lines = {
    "WorkCtl Neovim Lightweight Config (Isolated NVIM_APPNAME=workctl)",
    "----------------------------------------------------------------",
    "  <Space>w       Save current file (:write)",
    "  <Space>q       Quit with unsaved confirmation (:confirm quit)",
    "  <Space>h       Clear search highlight",
    "  <Space>bn/bp   Next / Previous buffer",
    "  <Space>bd      Close buffer (with unsaved confirmation)",
    "  Ctrl+Shift+Space  Release keyboard focus back to WorkCtl",
    "  Alt+Arrow      Switch WorkCtl workspace pane",
    "  :help          Full Neovim documentation",
  }
  vim.notify(table.concat(lines, "\n"), vim.log.levels.INFO, { title = "WorkCtl Editor" })
end, { desc = "Show WorkCtl Neovim quick reference" })
