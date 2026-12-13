#pragma once

#include <string>
#include <unordered_map>
#include <vector>

namespace STLEngine
{
	struct PropertyValue
	{
		std::string Value;
	};

	struct GameObject
	{
		int Id = 0;
		std::string Name;
		std::unordered_map<std::string, PropertyValue> Properties;
	};

	struct Scene
	{
		std::string Name;
		std::vector<GameObject> Objects;
	};
}
