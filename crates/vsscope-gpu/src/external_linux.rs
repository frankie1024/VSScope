#![cfg(target_os = "linux")]
#![allow(dead_code)]

use std::os::fd::{FromRawFd, OwnedFd, RawFd};

use ash::vk;

use crate::GpuError;

/// Vulkan DMA-BUF external memory surface exporter for Linux x64 (Mesa 24+ / NVIDIA).
pub struct LinuxDmaBufSurface {
    pub surface_id: u64,
    pub width: u32,
    pub height: u32,
    pub image: vk::Image,
    pub memory: vk::DeviceMemory,
    pub view: vk::ImageView,
    pub dma_buf_fd: RawFd,
    pub layout: vk::ImageLayout,
}

pub struct LinuxDmaBufAllocator {
    ext_fd: ash::khr::external_memory_fd::Device,
}

impl LinuxDmaBufAllocator {
    pub fn new(instance: &ash::Instance, device: &ash::Device) -> Self {
        Self {
            ext_fd: ash::khr::external_memory_fd::Device::new(instance, device),
        }
    }

    pub fn create_surface(
        &self,
        device: &ash::Device,
        mem_props: &vk::PhysicalDeviceMemoryProperties,
        surface_id: u64,
        width: u32,
        height: u32,
    ) -> Result<LinuxDmaBufSurface, GpuError> {
        let mut ext_img_info = vk::ExternalMemoryImageCreateInfo::default()
            .handle_types(vk::ExternalMemoryHandleTypeFlags::DMA_BUF_EXT);

        let img_info = vk::ImageCreateInfo::default()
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
            .tiling(vk::ImageTiling::LINEAR)
            .usage(vk::ImageUsageFlags::STORAGE | vk::ImageUsageFlags::TRANSFER_SRC)
            .sharing_mode(vk::SharingMode::EXCLUSIVE)
            .initial_layout(vk::ImageLayout::UNDEFINED)
            .push_next(&mut ext_img_info);

        let image = unsafe { device.create_image(&img_info, None)? };
        let reqs = unsafe { device.get_image_memory_requirements(image) };
        let Some(mem_type) = crate::find_memory_type(
            mem_props,
            reqs.memory_type_bits,
            vk::MemoryPropertyFlags::DEVICE_LOCAL,
        ) else {
            unsafe { device.destroy_image(image, None); }
            return Err(GpuError::NoMemoryType);
        };

        let mut export_info = vk::ExportMemoryAllocateInfo::default()
            .handle_types(vk::ExternalMemoryHandleTypeFlags::DMA_BUF_EXT);
        let mut dedicated_info = vk::MemoryDedicatedAllocateInfo::default().image(image);
        let alloc_info = vk::MemoryAllocateInfo::default()
            .allocation_size(reqs.size)
            .memory_type_index(mem_type)
            .push_next(&mut export_info)
            .push_next(&mut dedicated_info);

        let memory = unsafe {
            match device.allocate_memory(&alloc_info, None) {
                Ok(m) => m,
                Err(e) => {
                    device.destroy_image(image, None);
                    return Err(GpuError::Vk(e));
                }
            }
        };

        if let Err(e) = unsafe { device.bind_image_memory(image, memory, 0) } {
            unsafe {
                device.free_memory(memory, None);
                device.destroy_image(image, None);
            }
            return Err(GpuError::Vk(e));
        }

        let fd_info = vk::MemoryGetFdInfoKHR::default()
            .memory(memory)
            .handle_type(vk::ExternalMemoryHandleTypeFlags::DMA_BUF_EXT);
        let dma_buf_fd = unsafe {
            match self.ext_fd.get_memory_fd(&fd_info) {
                Ok(fd) => fd,
                Err(e) => {
                    device.free_memory(memory, None);
                    device.destroy_image(image, None);
                    return Err(GpuError::Vk(e));
                }
            }
        };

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
        let view = unsafe {
            match device.create_image_view(&view_info, None) {
                Ok(v) => v,
                Err(e) => {
                    drop(OwnedFd::from_raw_fd(dma_buf_fd));
                    device.free_memory(memory, None);
                    device.destroy_image(image, None);
                    return Err(GpuError::Vk(e));
                }
            }
        };

        Ok(LinuxDmaBufSurface {
            surface_id,
            width,
            height,
            image,
            memory,
            view,
            dma_buf_fd,
            layout: vk::ImageLayout::UNDEFINED,
        })
    }
}

impl LinuxDmaBufSurface {
    pub unsafe fn destroy(&mut self, device: &ash::Device) {
        unsafe {
            if self.dma_buf_fd >= 0 {
                drop(OwnedFd::from_raw_fd(self.dma_buf_fd));
                self.dma_buf_fd = -1;
            }
            device.destroy_image_view(self.view, None);
            device.destroy_image(self.image, None);
            device.free_memory(self.memory, None);
        }
    }
}
