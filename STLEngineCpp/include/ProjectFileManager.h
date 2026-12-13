#pragma once

#include "SceneModel.h"

#include <string>

namespace STLEngine
{
	class ProjectFileManager
	{
	public:
		bool SaveScene(const std::string& filePath, const Scene& scene) const;
		bool LoadScene(const std::string& filePath, Scene& scene) const;
	};
}
