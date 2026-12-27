#![cfg(windows)]

use ash::vk;
use windows::Win32::Foundation::{
    CloseHandle, DUPLICATE_SAME_ACCESS, DuplicateHandle, GENERIC_ALL, HANDLE,
};
use windows::Win32::Graphics::Direct3D::{D3D_DRIVER_TYPE_UNKNOWN, D3D_FEATURE_LEVEL_11_1};
use windows::Win32::Graphics::Direct3D11::{
    D3D11_BIND_RENDER_TARGET, D3D11_BIND_SHADER_RESOURCE, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
    D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX, D3D11_RESOURCE_MISC_SHARED_NTHANDLE, D3D11_SDK_VERSION,
    D3D11_TEXTURE2D_DESC, D3D11_USAGE_DEFAULT, D3D11CreateDevice, ID3D11Device, ID3D11Texture2D,
};
use windows::Win32::Graphics::Dxgi::Common::{DXGI_FORMAT_R8G8B8A8_UNORM, DXGI_SAMPLE_DESC};
use windows::Win32::Graphics::Dxgi::{
    CreateDXGIFactory1, IDXGIAdapter, IDXGIAdapter1, IDXGIFactory1, IDXGIResource1,
};
use windows::Win32::System::Threading::{GetCurrentProcess, OpenProcess, PROCESS_DUP_HANDLE};
use windows::core::Interface;

use crate::{GpuError, find_memory_type};

/// Minimal D3D11 texture allocator used ONLY to allocate a LUID-matched RGBA8 NT shared texture
/// that both Vulkan (import) and Avalonia ANGLE/D3D11 (zero-copy composite) can access directly.
pub struct Win32SharedAllocator {
    d3d_device: ID3D11Device,
    ext_mem_fn: ash::khr::external_memory_win32::Device,
}

pub struct Win32SharedSurface {
    pub surface_id: u64,
    pub width: u32,
    pub height: u32,
    ui_handle: Option<u64>,
    ui_pid: u32,
    pub image: vk::Image,
    pub view: vk::ImageView,
    pub memory: vk::DeviceMemory,
    pub initialized: bool,
    _d3d_tex: ID3D11Texture2D,
    local_handle: HANDLE,
}

impl Win32SharedAllocator {
    pub fn new(
        instance: &ash::Instance,
        device: &ash::Device,
        target_luid: [u8; 8],
    ) -> Result<Self, GpuError> {
        let factory: IDXGIFactory1 =
            unsafe { CreateDXGIFactory1() }.map_err(|e| GpuError::ExternalSurface(e.to_string()))?;

        let mut matched: Option<IDXGIAdapter1> = None;
        let mut idx = 0u32;
        while let Ok(adapter) = unsafe { factory.EnumAdapters1(idx) } {
            idx += 1;
            let Ok(desc) = (unsafe { adapter.GetDesc1() }) else {
                continue;
            };
            let mut luid = [0u8; 8];
            luid[0..4].copy_from_slice(&desc.AdapterLuid.LowPart.to_le_bytes());
            luid[4..8].copy_from_slice(&desc.AdapterLuid.HighPart.to_le_bytes());
            if luid == target_luid {
                matched = Some(adapter);
                break;
            }
        }
        let adapter: IDXGIAdapter = matched
            .ok_or_else(|| GpuError::ExternalSurface("No DXGI adapter matched Vulkan GPU LUID".into()))?
            .cast()
            .map_err(|e| GpuError::ExternalSurface(e.to_string()))?;

        let feature_levels = [D3D_FEATURE_LEVEL_11_1];
        let mut d3d_device = None;
        unsafe {
            D3D11CreateDevice(
                &adapter,
                D3D_DRIVER_TYPE_UNKNOWN,
                Default::default(),
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                Some(&feature_levels),
                D3D11_SDK_VERSION,
                Some(&mut d3d_device),
                None,
                None,
            )
        }
        .map_err(|e| GpuError::ExternalSurface(e.to_string()))?;

        let d3d_device =
            d3d_device.ok_or_else(|| GpuError::ExternalSurface("D3D11CreateDevice returned null".into()))?;
        let ext_mem_fn = ash::khr::external_memory_win32::Device::new(instance, device);

        Ok(Self {
            d3d_device,
            ext_mem_fn,
        })
    }

    pub fn create_surface(
        &self,
        device: &ash::Device,
        mem_props: &vk::PhysicalDeviceMemoryProperties,
        surface_id: u64,
        width: u32,
        height: u32,
        ui_pid: u32,
    ) -> Result<Win32SharedSurface, GpuError> {
        let desc = D3D11_TEXTURE2D_DESC {
            Width: width,
            Height: height,
            MipLevels: 1,
            ArraySize: 1,
            Format: DXGI_FORMAT_R8G8B8A8_UNORM,
            SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
            Usage: D3D11_USAGE_DEFAULT,
            BindFlags: (D3D11_BIND_SHADER_RESOURCE.0 | D3D11_BIND_RENDER_TARGET.0) as u32,
            CPUAccessFlags: 0,
            MiscFlags: (D3D11_RESOURCE_MISC_SHARED_NTHANDLE.0
                | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX.0) as u32,
        };

        let mut d3d_tex = None;
        unsafe { self.d3d_device.CreateTexture2D(&desc, None, Some(&mut d3d_tex)) }
            .map_err(|e| GpuError::ExternalSurface(e.to_string()))?;
        let d3d_tex =
            d3d_tex.ok_or_else(|| GpuError::ExternalSurface("CreateTexture2D returned null".into()))?;

        let dxgi_res: IDXGIResource1 = d3d_tex
            .cast()
            .map_err(|e| GpuError::ExternalSurface(e.to_string()))?;
        let local_handle = unsafe { dxgi_res.CreateSharedHandle(None, GENERIC_ALL.0, None) }
            .map_err(|e| GpuError::ExternalSurface(e.to_string()))?;

        let handle_type = vk::ExternalMemoryHandleTypeFlags::D3D11_TEXTURE;
        let mut ext_img_info = vk::ExternalMemoryImageCreateInfo::default().handle_types(handle_type);
        let img_info = vk::ImageCreateInfo::default()
            .push_next(&mut ext_img_info)
            .image_type(vk::ImageType::TYPE_2D)
            .format(vk::Format::R8G8B8A8_UNORM)
            .extent(vk::Extent3D {
                width,
                height,
                depth: 1,
            })
            .mip_levels(1)
            .array_layers(1)
            .samples(vk::SampleCountFlags::TYPE_1)
            .tiling(vk::ImageTiling::OPTIMAL)
            .usage(
                vk::ImageUsageFlags::STORAGE
                    | vk::ImageUsageFlags::TRANSFER_SRC
                    | vk::ImageUsageFlags::TRANSFER_DST,
            )
            .sharing_mode(vk::SharingMode::EXCLUSIVE)
            .initial_layout(vk::ImageLayout::UNDEFINED);

        let import_res = (|| -> Result<(vk::Image, vk::ImageView, vk::DeviceMemory), GpuError> {
            let image = unsafe { device.create_image(&img_info, None)? };
            let reqs = unsafe { device.get_image_memory_requirements(image) };

            let mut handle_props = vk::MemoryWin32HandlePropertiesKHR::default();
            if let Err(e) = unsafe {
                self.ext_mem_fn.get_memory_win32_handle_properties(
                    handle_type,
                    local_handle.0 as isize,
                    &mut handle_props,
                )
            } {
                unsafe { device.destroy_image(image, None) };
                return Err(GpuError::Vk(e));
            }

            // NVIDIA strictly requires intersecting image requirements and Win32 handle memory_type_bits.
            let valid_bits = reqs.memory_type_bits & handle_props.memory_type_bits;
            let Some(mem_type) =
                find_memory_type(mem_props, valid_bits, vk::MemoryPropertyFlags::DEVICE_LOCAL)
                    .or_else(|| find_memory_type(mem_props, valid_bits, vk::MemoryPropertyFlags::empty()))
            else {
                unsafe { device.destroy_image(image, None) };
                return Err(GpuError::NoMemoryType);
            };

            // NVIDIA strictly requires VkMemoryDedicatedAllocateInfo for imported D3D11 textures.
            let mut dedicated = vk::MemoryDedicatedAllocateInfo::default().image(image);
            let mut import_info = vk::ImportMemoryWin32HandleInfoKHR::default()
                .handle_type(handle_type)
                .handle(local_handle.0 as isize);
            let alloc_info = vk::MemoryAllocateInfo::default()
                .push_next(&mut dedicated)
                .push_next(&mut import_info)
                .allocation_size(reqs.size)
                .memory_type_index(mem_type);

            let memory = match unsafe { device.allocate_memory(&alloc_info, None) } {
                Ok(m) => m,
                Err(e) => {
                    unsafe { device.destroy_image(image, None) };
                    return Err(GpuError::Vk(e));
                }
            };
            if let Err(e) = unsafe { device.bind_image_memory(image, memory, 0) } {
                unsafe {
                    device.destroy_image(image, None);
                    device.free_memory(memory, None);
                }
                return Err(GpuError::Vk(e));
            }

            let view_info = vk::ImageViewCreateInfo::default()
                .image(image)
                .view_type(vk::ImageViewType::TYPE_2D)
                .format(vk::Format::R8G8B8A8_UNORM)
                .subresource_range(vk::ImageSubresourceRange {
                    aspect_mask: vk::ImageAspectFlags::COLOR,
                    base_mip_level: 0,
                    level_count: 1,
                    base_array_layer: 0,
                    layer_count: 1,
                });
            let view = match unsafe { device.create_image_view(&view_info, None) } {
                Ok(v) => v,
                Err(e) => {
                    unsafe {
                        device.destroy_image(image, None);
                        device.free_memory(memory, None);
                    }
                    return Err(GpuError::Vk(e));
                }
            };
            Ok((image, view, memory))
        })();

        let (image, view, memory) = match import_res {
            Ok(v) => v,
            Err(e) => {
                unsafe { let _ = CloseHandle(local_handle); }
                return Err(e);
            }
        };

        // Defer DuplicateHandle to the UI process until the first render succeeds (ensure_ui_handle)
        // so a failed render never leaks an orphaned NT handle into the UI process.
        Ok(Win32SharedSurface {
            surface_id,
            width,
            height,
            ui_handle: None,
            ui_pid,
            image,
            view,
            memory,
            initialized: false,
            _d3d_tex: d3d_tex,
            local_handle,
        })
    }
}

impl Win32SharedSurface {
    /// Duplicates the shared NT handle into the UI process on first successful render and caches it.
    pub fn ensure_ui_handle(&mut self) -> Result<u64, GpuError> {
        if let Some(h) = self.ui_handle {
            return Ok(h);
        }
        if self.local_handle.is_invalid() {
            return Err(GpuError::ExternalSurface(
                "External surface local handle is closed".into(),
            ));
        }
        let h = duplicate_handle_to_pid(self.local_handle, self.ui_pid)?;
        self.ui_handle = Some(h);
        Ok(h)
    }

    pub unsafe fn destroy(&mut self, device: &ash::Device) {
        unsafe {
            if self.view != vk::ImageView::null() {
                device.destroy_image_view(self.view, None);
                self.view = vk::ImageView::null();
            }
            if self.image != vk::Image::null() {
                device.destroy_image(self.image, None);
                self.image = vk::Image::null();
            }
            if self.memory != vk::DeviceMemory::null() {
                device.free_memory(self.memory, None);
                self.memory = vk::DeviceMemory::null();
            }
            if !self.local_handle.is_invalid() {
                let _ = CloseHandle(self.local_handle);
                self.local_handle = HANDLE::default();
            }
            self.ui_handle = None;
            self.initialized = false;
        }
    }
}

fn duplicate_handle_to_pid(source: HANDLE, target_pid: u32) -> Result<u64, GpuError> {
    unsafe {
        let target_proc = OpenProcess(PROCESS_DUP_HANDLE, false, target_pid)
            .map_err(|e| GpuError::ExternalSurface(format!("OpenProcess({target_pid}): {e}")))?;
        let mut duplicated = HANDLE::default();
        let res = DuplicateHandle(
            GetCurrentProcess(),
            source,
            target_proc,
            &mut duplicated,
            0,
            false,
            DUPLICATE_SAME_ACCESS,
        );
        let _ = CloseHandle(target_proc);
        res.map_err(|e| GpuError::ExternalSurface(format!("DuplicateHandle: {e}")))?;
        Ok(duplicated.0 as usize as u64)
    }
}
