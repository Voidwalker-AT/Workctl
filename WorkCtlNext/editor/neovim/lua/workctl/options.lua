-- WorkCtl Neovim Options (lightweight, built-in Neovim features only)

local opt = vim.opt

-- UI & gutter
opt.termguicolors = true
opt.number = true
opt.relativenumber = true
opt.signcolumn = "yes"
opt.cursorline = true
opt.scrolloff = 4
opt.sidescrolloff = 6
opt.wrap = false
opt.showmode = true
opt.laststatus = 2
opt.ruler = true

-- Minimal status line: file, modified flag, readonly, filetype, pos, percent
opt.statusline = " %f %m%r%= %y  %l:%c  %p%% "

-- Indentation & editing
opt.expandtab = true
opt.tabstop = 4
opt.shiftwidth = 4
opt.softtabstop = 4
opt.smartindent = true
opt.autoindent = true

-- Search
opt.hlsearch = true
opt.incsearch = true
opt.ignorecase = true
opt.smartcase = true

-- Mouse, clipboard, undo, and file safety
opt.mouse = "a"
opt.clipboard = "unnamedplus"
opt.undofile = true
opt.confirm = true -- Prompt before closing unsaved buffers instead of failing silently
opt.updatetime = 300
opt.timeoutlen = 400
opt.splitright = true
opt.splitbelow = true
opt.encoding = "utf-8"
opt.fileencoding = "utf-8"

vim.cmd("filetype plugin indent on")
vim.cmd("syntax enable")
