#include "ProjectFileManager.h"

#include <fstream>
#include <iomanip>
#include <limits>
#include <utility>

namespace STLEngine
{
	bool ProjectFileManager::SaveScene(const std::string& filePath, const Scene& scene) const
	{
		std::ofstream stream(filePath, std::ios::out | std::ios::trunc);
		if (!stream.is_open())
		{
			return false;
		}

		stream << "SCENE " << std::quoted(scene.Name) << '\n';

		for (const auto& object : scene.Objects)
		{
			stream << "OBJECT " << object.Id << " " << std::quoted(object.Name) << '\n';

			for (const auto& propertyPair : object.Properties)
			{
				stream << "PROPERTY " << std::quoted(propertyPair.first) << " "
					   << std::quoted(propertyPair.second.Value) << '\n';
			}

			stream << "ENDOBJECT\n";
		}

		return stream.good();
	}

	bool ProjectFileManager::LoadScene(const std::string& filePath, Scene& scene) const
	{
		std::ifstream stream(filePath);
		if (!stream.is_open())
		{
			return false;
		}

		Scene loadedScene;
		GameObject* currentObject = nullptr;

		std::string token;
		while (stream >> token)
		{
			if (token == "SCENE")
			{
				if (!(stream >> std::quoted(loadedScene.Name)))
				{
					return false;
				}
			}
			else if (token == "OBJECT")
			{
				GameObject object;
				if (!(stream >> object.Id >> std::quoted(object.Name)))
				{
					return false;
				}

				loadedScene.Objects.push_back(std::move(object));
				currentObject = &loadedScene.Objects.back();
			}
			else if (token == "PROPERTY")
			{
				if (currentObject == nullptr)
				{
					return false;
				}

				std::string name;
				std::string value;
				if (!(stream >> std::quoted(name) >> std::quoted(value)))
				{
					return false;
				}

				currentObject->Properties[name] = PropertyValue{ value };
			}
			else if (token == "ENDOBJECT")
			{
				currentObject = nullptr;
			}
			else
			{
				return false;
			}

			stream.ignore(std::numeric_limits<std::streamsize>::max(), '\n');
		}

		scene = std::move(loadedScene);
		return true;
	}
}
